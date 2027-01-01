//! Texts of the rule model: fields, operators, actions, history and notices. Rule values are user or import data and are
//! shown sanitized.

use crate::strings::{find, tr, trf};
use mailmonitor_core::{
    agents::AgentTarget,
    import::ImportNotice,
    rules::{
        RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleEvaluationWarning, RuleField, RuleGroupMode,
        RuleHistoryOutcome, RuleOperator, RuleWarningKind, transfer::RuleTransferNotice,
    },
};
use mailmonitor_security::text::clean_single_line;
use std::collections::BTreeMap;

/// Longest rule value quoted in a summary.
const MAX_QUOTED_VALUE: usize = 60;

pub fn field(field: RuleField) -> &'static str {
    tr(match field {
        RuleField::SenderAddress => "RuleField_SenderAddress",
        RuleField::SenderDisplayName => "RuleField_SenderDisplayName",
        RuleField::SenderDomain => "RuleField_SenderDomain",
        RuleField::Subject => "RuleField_Subject",
        RuleField::Recipient => "RuleField_Recipient",
        RuleField::SizeBytes => "RuleField_SizeBytes",
        RuleField::AgeMinutes => "RuleField_AgeMinutes",
        RuleField::Header => "RuleField_Header",
        RuleField::Body => "RuleField_Body",
        RuleField::HasAttachments => "RuleField_HasAttachments",
        RuleField::Account => "RuleField_Account",
        RuleField::Folder => "RuleField_Folder",
        RuleField::IsRead => "RuleField_IsRead",
    })
}

/// `negate` selects the "does not ..." form.
pub fn operator(operator: RuleOperator, negate: bool) -> String {
    use RuleOperator::*;
    let key = match (operator, negate) {
        (Contains, false) => "RuleOp_Contains",
        (Contains, true) => "RuleOp_NotContains",
        (Equals, false) => "RuleOp_Equals",
        (Equals, true) => "RuleOp_NotEquals",
        (StartsWith, false) => "RuleOp_StartsWith",
        (StartsWith, true) => "RuleOp_NotStartsWith",
        (EndsWith, false) => "RuleOp_EndsWith",
        (EndsWith, true) => "RuleOp_NotEndsWith",
        (Wildcard, false) => "RuleOp_Wildcard",
        (Wildcard, true) => "RuleOp_NotWildcard",
        (Regex, false) => "RuleOp_Regex",
        (Regex, true) => "RuleOp_NotRegex",
        (GreaterThan, false) => "RuleOp_GreaterThan",
        (LessThan, false) => "RuleOp_LessThan",
        (GreaterOrEqual, false) => "RuleOp_GreaterOrEqual",
        (LessOrEqual, false) => "RuleOp_LessOrEqual",
        (IsTrue, false) | (IsFalse, true) => "RuleOp_IsTrue",
        (IsFalse, false) | (IsTrue, true) => "RuleOp_IsFalse",
        (_, true) => return trf("RuleOp_NotFormat", &[&self::operator(operator, false)]),
    };
    tr(key).into()
}

pub fn action(kind: RuleActionKind) -> &'static str {
    tr(match kind {
        RuleActionKind::Highlight => "RuleAction_Highlight",
        RuleActionKind::AssignCategory => "RuleAction_AssignCategory",
        RuleActionKind::SuppressNotification => "RuleAction_SuppressNotification",
        RuleActionKind::PlaySound => "RuleAction_PlaySound",
        RuleActionKind::Flag => "RuleAction_Flag",
        RuleActionKind::MarkRead => "RuleAction_MarkRead",
        RuleActionKind::MoveToTrash => "RuleAction_MoveToTrash",
        RuleActionKind::MoveToFolder => "RuleAction_MoveToFolder",
        RuleActionKind::ReportSpam => "RuleAction_ReportSpam",
        RuleActionKind::Protect => "RuleAction_Protect",
        RuleActionKind::MarkForDeletion => "RuleAction_MarkForDeletion",
        RuleActionKind::DeletePermanently => "RuleAction_DeletePermanently",
    })
}

/// One action with its category, folder or colour.
pub fn action_with_argument(value: &RuleAction) -> String {
    let argument = clean_single_line(value.argument.as_deref().unwrap_or_default(), MAX_QUOTED_VALUE);
    let key = match value.kind {
        _ if argument.is_empty() => return action(value.kind).into(),
        RuleActionKind::AssignCategory => "RuleAction_CategoryFormat",
        RuleActionKind::MoveToFolder => "RuleAction_MoveToFolderFormat",
        RuleActionKind::Highlight => "RuleAction_HighlightFormat",
        _ => return action(value.kind).into(),
    };
    trf(key, &[&argument])
}

fn join_actions(texts: Vec<String>) -> String {
    if texts.is_empty() { tr("Rules_NoActions").into() } else { texts.join(", ") }
}

pub fn actions(actions: &[RuleAction]) -> String {
    join_actions(actions.iter().map(action_with_argument).collect())
}

/// Name of an agent, also of one that is no longer set up.
pub fn agent_name(target: Option<&AgentTarget>) -> String {
    let name = clean_single_line(target.map(|t| t.name.as_str()).unwrap_or_default(), 100);
    if name.is_empty() { tr("RuleEditor_HandoffUnknown").into() } else { name }
}

pub fn handoff(target: Option<&AgentTarget>) -> String {
    trf("RuleAction_HandoffFormat", &[&agent_name(target)])
}

/// For the rule list: actions that change the server first, so that they stay visible when the line is cut, and no colour
/// code, because the list shows the colour itself.
pub fn compact_actions(actions: &[RuleAction]) -> String {
    let mut ordered: Vec<_> = actions.iter().collect();
    ordered.sort_by_key(|a| match a.kind {
        kind if kind.is_destructive() => 0,
        kind if kind.changes_server_state() => 1,
        _ => 2,
    });
    let text = |a: &RuleAction| if a.kind == RuleActionKind::Highlight { action(a.kind).into() } else { action_with_argument(a) };
    join_actions(ordered.into_iter().map(text).collect())
}

/// One line about the conditions, with nested groups in parentheses, cut to `max` characters.
pub fn conditions(root: &RuleConditionGroup, max: usize) -> String {
    conditions_with(root, max, MAX_QUOTED_VALUE)
}

/// All conditions with their whole values, cut only when they are extremely long.
pub fn whole_conditions(root: &RuleConditionGroup) -> String {
    conditions_with(root, 1500, 500)
}

fn conditions_with(root: &RuleConditionGroup, max: usize, max_value: usize) -> String {
    let text = group(root, 0, max_value);
    if text.is_empty() {
        tr("Rules_NoConditions").into()
    } else if text.chars().count() <= max {
        text
    } else {
        text.chars().take(max.saturating_sub(1).max(1)).chain(['…']).collect()
    }
}

fn condition(value: &RuleCondition, max_value: usize) -> String {
    let header = value.header_name.as_deref().filter(|h| value.field == RuleField::Header && !h.trim().is_empty());
    let name = match header {
        Some(header) => trf("RuleField_HeaderNamed", &[&clean_single_line(header, max_value)]),
        None => field(value.field).into(),
    };
    let operator = operator(value.operator, value.negate);
    if matches!(value.operator, RuleOperator::IsTrue | RuleOperator::IsFalse) {
        return trf("RuleSummary_ConditionBoolean", &[&name, &operator]);
    }
    trf("RuleSummary_Condition", &[&name, &operator, &clean_single_line(&value.value, max_value)])
}

fn group(value: &RuleConditionGroup, depth: usize, max_value: usize) -> String {
    if depth > 8 {
        return String::new();
    }
    let children =
        value.groups.iter().map(|g| group(g, depth + 1, max_value)).filter(|t| !t.is_empty()).map(|t| format!("({t})"));
    let parts: Vec<_> = value.conditions.iter().map(|c| condition(c, max_value)).chain(children).collect();
    if parts.is_empty() {
        return String::new();
    }
    let joined = parts.join(tr(if value.mode == RuleGroupMode::Any { "RuleSummary_Or" } else { "RuleSummary_And" }));
    if value.negate { trf("RuleSummary_NoneOf", &[&joined]) } else { joined }
}

pub fn history_outcome(outcome: RuleHistoryOutcome) -> &'static str {
    tr(match outcome {
        RuleHistoryOutcome::Simulated => "RuleHistory_Outcome_Simulated",
        RuleHistoryOutcome::Executed => "RuleHistory_Outcome_Executed",
        RuleHistoryOutcome::Skipped => "RuleHistory_Outcome_Skipped",
        RuleHistoryOutcome::Failed => "RuleHistory_Outcome_Failed",
    })
}

/// A reason code of the rule engine or an error code of an operation; an unknown code is shown as it is.
pub fn history_reason(reason: Option<&str>) -> String {
    let code = clean_single_line(reason.unwrap_or_default(), 60);
    if code.is_empty() {
        return code;
    }
    find(&format!("RuleHistory_Reason_{code}")).map_or_else(|| trf("RuleHistory_Reason_Other", &[&code]), str::to_owned)
}

pub fn transfer_notice(notice: &RuleTransferNotice) -> String {
    let mut text =
        find(&format!("RuleTransfer_Notice_{}", notice.code.as_str())).unwrap_or(tr("RuleTransfer_Notice_Other")).to_owned();
    let argument = clean_single_line(notice.argument.as_deref().unwrap_or_default(), 160);
    if !argument.is_empty() {
        text = trf("Import_Notice_WithArgument", &[&text, &argument]);
    }
    let name = clean_single_line(notice.rule_name.as_deref().unwrap_or_default(), 100);
    if name.is_empty() { text } else { trf("RuleTransfer_NoticeForRule", &[&name, &text]) }
}

/// Notice of an import, followed by its argument and the line in the source.
pub fn import_notice(notice: &ImportNotice) -> String {
    let mut text = find(&format!("Import_Notice_{}", notice.code.as_str())).unwrap_or(tr("Import_Notice_Other")).to_owned();
    let argument = clean_single_line(notice.argument.as_deref().unwrap_or_default(), 80);
    if !argument.is_empty() {
        text = trf("Import_Notice_WithArgument", &[&text, &argument]);
    }
    match notice.line {
        Some(line) if line > 0 => trf("Import_Notice_WithLine", &[&text, &line.to_string()]),
        _ => text,
    }
}

fn warning(kind: RuleWarningKind) -> &'static str {
    tr(match kind {
        RuleWarningKind::RegexTimeout => "RuleWarning_RegexTimeout",
        RuleWarningKind::InvalidPattern => "RuleWarning_InvalidPattern",
        RuleWarningKind::PatternTooLong => "RuleWarning_PatternTooLong",
        RuleWarningKind::InvalidNumber => "RuleWarning_InvalidNumber",
        RuleWarningKind::OperatorNotSupported => "RuleWarning_OperatorNotSupported",
        RuleWarningKind::MissingHeaderName => "RuleWarning_MissingHeaderName",
        RuleWarningKind::DepthExceeded => "RuleWarning_DepthExceeded",
        RuleWarningKind::DestructiveActionNotAuthorized => "RuleWarning_DestructiveActionNotAuthorized",
        RuleWarningKind::DestructiveActionProtected => "RuleWarning_DestructiveActionProtected",
        RuleWarningKind::ConflictingDestructiveAction => "RuleWarning_ConflictingDestructiveAction",
        RuleWarningKind::InvalidAction => "RuleWarning_InvalidAction",
        RuleWarningKind::SimulatedStopProcessing => "RuleWarning_SimulatedStopProcessing",
        RuleWarningKind::BodyUnavailable => "RuleWarning_BodyUnavailable",
        RuleWarningKind::DestructiveLimitReached => "RuleWarning_DestructiveLimitReached",
    })
}

/// How often each kind of warning occurred: "3 × a regular expression took too long; 1 × ...".
pub fn warning_summary(warnings: &[RuleEvaluationWarning]) -> String {
    let mut counts = BTreeMap::new();
    for item in warnings {
        counts.entry(item.kind as u8).or_insert((item.kind, 0)).1 += 1;
    }
    counts.values().map(|(kind, count)| format!("{count} × {}", warning(*kind))).collect::<Vec<_>>().join("; ")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use mailmonitor_core::{
        import::ImportNoticeCode,
        rules::{
            history_reasons as reasons,
            transfer::{RuleTransferNoticeCode, RuleTransferNoticeSeverity},
        },
    };

    #[test]
    fn every_code_has_a_text() {
        use reasons::*;
        for reason in [
            READ_ONLY_ACCOUNT,
            NOT_AUTHORIZED,
            PROTECTED,
            CONFLICTING_DESTRUCTIVE_ACTION,
            DESTRUCTIVE_LIMIT_REACHED,
            ALREADY_APPLIED,
            ALREADY_PROCESSED,
            PENDING_CONFIRMATION,
            AMBIGUOUS,
            LOCAL_ONLY,
            PROTECTION_UNKNOWN,
            "MovedToTrash",
        ] {
            assert!(find(&format!("RuleHistory_Reason_{reason}")).is_some(), "{reason}");
        }
        use RuleTransferNoticeCode::*;
        for code in [
            InvalidFormat,
            UnsupportedVersion,
            TooLarge,
            RuleUnreadable,
            RuleInvalid,
            RuleSetToSimulation,
            RuleIdReplaced,
            AccountScopeRemoved,
            RuleDisabledNoAccount,
        ] {
            assert!(find(&format!("RuleTransfer_Notice_{}", code.as_str())).is_some(), "{code:?}");
        }
        for code in ImportNoticeCode::ALL {
            assert!(find(&format!("Import_Notice_{}", code.as_str())).is_some(), "{code:?}");
        }
    }

    #[test]
    fn conditions_are_described_in_one_line() {
        let _language = test_language(Language::English);
        let condition = |field, operator, value: &str, negate| RuleCondition {
            field,
            operator,
            value: value.into(),
            header_name: Some("X-Spam".into()),
            case_sensitive: false,
            negate,
        };
        let nested = RuleConditionGroup {
            mode: RuleGroupMode::Any,
            negate: true,
            conditions: vec![
                condition(RuleField::Header, RuleOperator::Equals, "yes", false),
                condition(RuleField::IsRead, RuleOperator::IsTrue, "", true),
            ],
            ..Default::default()
        };
        let root = RuleConditionGroup {
            conditions: vec![condition(RuleField::Subject, RuleOperator::Contains, "a\nb", true)],
            groups: vec![nested, RuleConditionGroup::default()],
            ..Default::default()
        };
        assert_eq!(
            conditions(&root, 300),
            "Subject does not contain \"a b\" and (none of (Header X-Spam is \"yes\" or Is read: no))"
        );
        assert_eq!(conditions(&root, 10), "Subject d…");
        assert_eq!(conditions(&RuleConditionGroup::default(), 300), tr("Rules_NoConditions"));
        assert_eq!(operator(RuleOperator::LessThan, true), "not (is less than)");
    }

    #[test]
    fn unknown_reasons_and_notice_details_are_shown_cleaned() {
        let _language = test_language(Language::English);
        assert_eq!(history_reason(None), "");
        assert_eq!(history_reason(Some("Network\u{202e}")), trf("RuleHistory_Reason_Other", &["Network"]));
        let notice = RuleTransferNotice {
            severity: RuleTransferNoticeSeverity::Warning,
            code: RuleTransferNoticeCode::RuleInvalid,
            rule_name: Some("My\nrule".into()),
            argument: Some("problem".into()),
        };
        let text = transfer_notice(&notice);
        assert!(text.starts_with("My rule: ") && text.contains("problem"), "{text}");
        let text = import_notice(&ImportNotice::warning(ImportNoticeCode::RuleActionUnsupported).arg("Print").at(3));
        assert!(text.contains("Print") && text.contains('3'), "{text}");
    }
}
