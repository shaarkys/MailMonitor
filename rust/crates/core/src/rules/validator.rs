//! Static checks for a rule before it is saved or activated. Messages describe only the rule configuration.
use super::evaluator::{
    FieldKind, RuleEvaluatorOptions, compile_regex, field_kind, is_operator_supported, is_pattern_operator, normalize,
    parse_number, utf16_len,
};
use super::{MailRule, RuleActionKind, RuleCondition, RuleConditionGroup, RuleField, RuleOperator};

/// A rule validation finding.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleValidationProblem {
    /// Invariant English description.
    pub message: String,
    /// True when the rule or part of it cannot work as written; false for safety notices.
    pub is_error: bool,
}

/// The messages of [`validate_detailed`]; empty = the rule is valid.
pub fn validate(rule: &MailRule, options: &RuleEvaluatorOptions) -> Vec<String> {
    validate_detailed(rule, options).into_iter().map(|p| p.message).collect()
}

/// Validates a rule against the limits the evaluator will apply and separates errors from safety notices.
pub fn validate_detailed(rule: &MailRule, options: &RuleEvaluatorOptions) -> Vec<RuleValidationProblem> {
    let mut problems = Problems(vec![]);
    if rule.name.trim().is_empty() {
        problems.error("Rule name is empty.");
    }
    let mut count = 0;
    validate_group(&rule.conditions, 1, options, &mut problems, &mut count);
    if count == 0 {
        problems.error("Rule has no conditions; a rule without conditions never matches.");
    }
    validate_actions(rule, &mut problems);
    problems.0
}

struct Problems(Vec<RuleValidationProblem>);
impl Problems {
    fn error(&mut self, message: impl Into<String>) {
        self.0.push(RuleValidationProblem { message: message.into(), is_error: true });
    }
    fn notice(&mut self, message: impl Into<String>) {
        self.0.push(RuleValidationProblem { message: message.into(), is_error: false });
    }
}

fn validate_group(
    group: &RuleConditionGroup,
    depth: usize,
    options: &RuleEvaluatorOptions,
    problems: &mut Problems,
    count: &mut usize,
) {
    if depth > options.max_condition_depth {
        problems.error(format!(
            "Condition groups are nested deeper than {} levels; the deeper groups are not evaluated.",
            options.max_condition_depth
        ));
        return;
    }
    for condition in &group.conditions {
        *count += 1;
        validate_condition(condition, *count, options, problems);
    }
    for child in &group.groups {
        validate_group(child, depth + 1, options, problems, count);
    }
}

fn validate_condition(condition: &RuleCondition, index: usize, options: &RuleEvaluatorOptions, problems: &mut Problems) {
    let prefix = format!("Condition {index} ({:?} {:?})", condition.field, condition.operator);
    let kind = field_kind(condition.field);
    if !is_operator_supported(kind, condition.operator) {
        problems.error(format!("{prefix}: operator is not applicable to this field."));
        return;
    }
    if condition.field == RuleField::Header && condition.header_name.as_deref().unwrap_or("").trim().is_empty() {
        problems.error(format!("{prefix}: header name is missing."));
    }
    if kind == FieldKind::Number && parse_number(&condition.value).is_none() {
        problems.error(format!("{prefix}: value is not an integer."));
    }
    if is_pattern_operator(condition.operator) {
        if utf16_len(&condition.value) > options.max_pattern_length {
            problems.error(format!("{prefix}: pattern is longer than {} characters.", options.max_pattern_length));
        } else if condition.operator == RuleOperator::Regex
            && let Err(error) =
                compile_regex(&normalize(&condition.value), !condition.case_sensitive, options.regex_backtrack_limit)
        {
            problems.error(format!("{prefix}: {error}."));
        }
    }
}

fn validate_actions(rule: &MailRule, problems: &mut Problems) {
    let has = |kind| rule.actions.iter().any(|a| a.kind == kind);
    if rule.actions.is_empty() && rule.agent_handoff.is_none() {
        problems.error("Rule has no actions.");
        return;
    }
    for action in &rule.actions {
        if action.kind == RuleActionKind::MoveToFolder && action.argument.as_deref().unwrap_or("").trim().is_empty() {
            problems.error("MoveToFolder action has no target folder.");
        }
    }
    if has(RuleActionKind::MarkForDeletion) && has(RuleActionKind::Protect) {
        problems.notice("Rule contains both Protect and MarkForDeletion; the message is never marked for deletion.");
    }
    let destructive = rule.actions.iter().filter(|a| a.kind.is_destructive()).count();
    if destructive == 0 {
        return;
    }
    if !rule.destructive_actions_authorized {
        problems.notice("Rule contains destructive actions that are not authorized; they will not be executed until authorized.");
    }
    if destructive > 1 {
        problems.notice("Rule contains more than one destructive action; only the first is executed.");
    }
    if has(RuleActionKind::Protect) {
        problems.notice("Rule contains both Protect and destructive actions; the destructive actions are never executed.");
    }
}

#[cfg(test)]
mod tests {
    use super::super::evaluator::{RuleEvaluation as _, RuleEvaluator, testing::*};
    use super::super::*;
    use super::*;
    use std::sync::Arc;

    fn valid() -> RuleCondition {
        subject_contains("report")
    }
    fn messages(rule: &MailRule) -> Vec<String> {
        validate(rule, &RuleEvaluatorOptions::default())
    }
    fn assert_problem(rule: &MailRule, text: &str) {
        let problems = messages(rule);
        assert!(problems.iter().any(|p| p.contains(text)), "{text}: {problems:?}");
    }
    fn with_actions(authorized: bool, actions: Vec<RuleAction>) -> MailRule {
        MailRule { destructive_actions_authorized: authorized, actions, ..rule(valid()) }
    }

    #[test]
    fn valid_rule_has_no_problems() {
        let mut header = condition(RuleField::Header, RuleOperator::Regex, "^yes$");
        header.header_name = Some("X-Spam-Flag".into());
        let mut r = rule(valid());
        r.conditions = group(
            RuleGroupMode::All,
            &[
                valid(),
                condition(RuleField::SizeBytes, RuleOperator::GreaterThan, "1000"),
                header,
                condition(RuleField::IsRead, RuleOperator::IsFalse, ""),
                condition(RuleField::Subject, RuleOperator::Wildcard, "(*)[?]"),
            ],
        );
        assert_eq!(messages(&r), Vec::<String>::new());
    }

    #[test]
    fn invalid_conditions_are_reported() {
        assert_problem(&rule(condition(RuleField::Subject, RuleOperator::Regex, "([")), "invalid regular expression");
        for (field, op) in [
            (RuleField::Subject, RuleOperator::GreaterThan),
            (RuleField::SizeBytes, RuleOperator::Contains),
            (RuleField::HasAttachments, RuleOperator::Equals),
            (RuleField::Body, RuleOperator::IsTrue),
        ] {
            assert_problem(&rule(condition(field, op, "1")), "operator is not applicable");
        }
        let mut header = condition(RuleField::Header, RuleOperator::Contains, "x");
        header.header_name = Some(" ".into());
        assert_problem(&rule(header), "header name is missing");
        assert_problem(&rule(condition(RuleField::AgeMinutes, RuleOperator::LessThan, "ten")), "not an integer");
    }

    #[test]
    fn too_long_pattern_and_depth_use_the_given_limits() {
        let options = RuleEvaluatorOptions { max_pattern_length: 3, ..Default::default() };
        let problems = validate(&rule(condition(RuleField::Subject, RuleOperator::Wildcard, "abcd")), &options);
        assert!(problems.iter().any(|p| p.contains("longer than 3")));

        let options = RuleEvaluatorOptions { max_condition_depth: 1, ..Default::default() };
        let mut nested = rule(valid());
        nested.conditions.groups = vec![group(RuleGroupMode::All, &[valid()])];
        assert!(validate(&nested, &options).iter().any(|p| p.contains("nested deeper")));
    }

    #[test]
    fn destructive_actions_need_authorization_and_a_target() {
        assert_problem(&with_actions(false, vec![trash()]), "not authorized");
        assert!(messages(&with_actions(true, vec![trash()])).is_empty());
        assert_problem(&with_actions(true, vec![move_to(None)]), "no target folder");
        let both = with_actions(true, vec![trash(), move_to(Some("x")), protect()]);
        assert_problem(&both, "both Protect and destructive");
        assert_problem(&both, "more than one destructive");
    }

    #[test]
    fn no_conditions_no_actions_and_empty_name() {
        let empty = MailRule { conditions: Default::default(), actions: vec![], name: " ".into(), ..rule(valid()) };
        for text in ["no conditions", "no actions", "name is empty"] {
            assert_problem(&empty, text);
        }
    }

    #[test]
    fn mark_for_deletion_is_valid_and_protect_combination_is_a_notice() {
        let mark = action(RuleActionKind::MarkForDeletion, None);
        assert!(messages(&with_actions(false, vec![mark.clone()])).is_empty());
        let problems = validate_detailed(&with_actions(false, vec![mark, protect()]), &Default::default());
        assert_eq!(problems.len(), 1);
        assert!(!problems[0].is_error && problems[0].message.contains("Protect and MarkForDeletion"));
    }

    #[test]
    fn detailed_validation_separates_errors_from_safety_notices() {
        let mut r = rule(condition(RuleField::Subject, RuleOperator::Regex, "(["));
        r.actions = vec![trash(), protect()];
        let problems = validate_detailed(&r, &Default::default());
        assert!(problems.iter().any(|p| p.is_error && p.message.contains("regular expression")));
        assert!(problems.iter().any(|p| !p.is_error && p.message.contains("not authorized")));
        assert!(problems.iter().any(|p| !p.is_error && p.message.contains("Protect")));
        assert_eq!(problems.into_iter().map(|p| p.message).collect::<Vec<_>>(), messages(&r));
    }

    #[test]
    fn has_destructive_actions() {
        let mark_read = action(RuleActionKind::MarkRead, None);
        assert!(!with_actions(false, vec![highlight("#1"), protect(), mark_read]).has_destructive_actions());
        let permanent = action(RuleActionKind::DeletePermanently, None);
        for a in [trash(), move_to(Some("x")), action(RuleActionKind::ReportSpam, None), permanent] {
            assert!(with_actions(false, vec![highlight("#1"), a]).has_destructive_actions());
        }
    }

    #[test]
    fn as_imported_safe_forces_simulation_and_revokes_authorization() {
        let original = MailRule { order: 7, stop_processing: true, ..with_actions(true, vec![trash()]) };
        let imported = original.as_imported_safe();
        assert_eq!(imported.mode, RuleExecutionMode::Simulation);
        assert!(!imported.destructive_actions_authorized);
        assert_eq!((imported.id, imported.order), (original.id, original.order));
        assert_eq!((&imported.actions, &imported.conditions), (&original.actions, &original.conditions));
        assert_eq!(original.mode, RuleExecutionMode::Active);
        let m = message();
        assert!(RuleEvaluator::default().evaluate(&[Arc::new(imported)], &context(&m)).effective_actions.is_empty());
    }

    #[test]
    fn the_hash_tells_permanent_deletion_from_the_trash_but_ignores_the_reach() {
        let permanent = with_actions(true, vec![action(RuleActionKind::DeletePermanently, None)]);
        let trashing = with_actions(true, vec![trash()]);
        assert_ne!(fingerprint::compute_rule(&permanent), fingerprint::compute_rule(&trashing));
        let wide = MailRule { applies_to: RuleReach::All, ..trashing.clone() };
        assert_eq!(fingerprint::compute_rule(&wide), fingerprint::compute_rule(&trashing));
        let covers = |reach: RuleReach| [reach.covers_existing(false), reach.covers_existing(true)];
        assert_eq!(covers(RuleReach::New), [false, false]);
        assert_eq!(covers(RuleReach::Unread), [true, false]);
        assert_eq!(covers(RuleReach::All), [true, true]);
    }

    #[test]
    fn execution_settings_are_clamped_when_used() {
        let settings = RuleExecutionSettings {
            max_body_fetch_bytes: 1,
            max_body_text_chars: i32::MAX,
            max_body_fetches_per_cycle: -5,
            ..Default::default()
        };
        assert_eq!(settings.effective_max_body_fetch_bytes(), 16 * 1024);
        assert_eq!(settings.effective_max_body_text_chars(), 256 * 1024);
        assert_eq!(settings.effective_max_body_fetches_per_cycle(), 0);
        assert!(RuleExecutionSettings::default().allow_body_fetch_for_rules);
    }
}
