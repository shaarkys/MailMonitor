//! Local rule engine: pure, deterministic and thread-safe.
//!
//! * **Order.** Enabled rules run by `order`, then id. A rule scoped to other accounts is skipped.
//! * **Three-valued logic.** A condition is unknown when the data is missing (no size, no read state, missing header, body
//!   not retrieved, ...) or cannot be evaluated (invalid pattern, match limit, bad number, excessive nesting). Negation keeps
//!   unknown unknown. A rule matches only when its root group is definitely true, and never without any leaf condition, so
//!   an empty rule can never act on every message.
//! * **Simulation.** Matching simulation rules are reported but contribute no effective actions, do not protect and do not
//!   stop later rules.
//! * **Destructive actions** need the rule's authorization and an unprotected message. `Protect` of an active matching rule
//!   covers that rule and all later ones. At most one destructive action per message becomes effective.
use super::{
    MailRule, RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleEvaluationContext, RuleEvaluationResult,
    RuleEvaluationWarning, RuleExecutionMode, RuleField, RuleGroupMode, RuleMatch, RuleOperator, RuleWarningKind,
    fingerprint::to_upper_invariant,
};
use crate::{accounts::AccountSettings, messages::MessageSummary};
use std::{
    borrow::Cow,
    collections::HashMap,
    fmt,
    sync::{Arc, Mutex, PoisonError},
};
use unicode_normalization::{UnicodeNormalization, is_nfc};

/// Evaluates rules against one message without I/O. Problems inside rules are reported as warnings, never as failures.
pub trait RuleEvaluation: Send + Sync {
    fn evaluate(&self, rules: &[Arc<MailRule>], context: &RuleEvaluationContext<'_>) -> RuleEvaluationResult;
}

/// Limits that bound the cost of untrusted rule/message combinations.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleEvaluatorOptions {
    /// Backtracking steps of one regular expression match (replaces the 100 ms timeout of the .NET application).
    pub regex_backtrack_limit: usize,
    /// Nesting depth of condition groups; the root group has depth 1.
    pub max_condition_depth: usize,
    /// Length of a regular expression or wildcard pattern in UTF-16 units.
    pub max_pattern_length: usize,
}
impl RuleEvaluatorOptions {
    /// Largest accepted `regex_backtrack_limit`.
    pub const MAX_REGEX_BACKTRACK_LIMIT: usize = 10_000_000;

    /// Describes the first limit outside its valid range.
    pub fn validate(&self) -> Result<(), String> {
        if !(1..=Self::MAX_REGEX_BACKTRACK_LIMIT).contains(&self.regex_backtrack_limit) {
            return Err(format!("regex_backtrack_limit must be between 1 and {}.", Self::MAX_REGEX_BACKTRACK_LIMIT));
        }
        if self.max_condition_depth < 1 {
            return Err("max_condition_depth must be at least 1.".into());
        }
        if self.max_pattern_length < 1 {
            return Err("max_pattern_length must be at least 1.".into());
        }
        Ok(())
    }
}
impl Default for RuleEvaluatorOptions {
    fn default() -> Self {
        Self { regex_backtrack_limit: 1_000_000, max_condition_depth: 8, max_pattern_length: 1000 }
    }
}

/// True when the rule has at least one body condition at any nesting depth.
pub fn needs_body(rule: &MailRule) -> bool {
    fn group_needs_body(group: &RuleConditionGroup, depth: usize) -> bool {
        depth <= 64
            && (group.conditions.iter().any(|c| c.field == RuleField::Body)
                || group.groups.iter().any(|g| group_needs_body(g, depth + 1)))
    }
    group_needs_body(&rule.conditions, 1)
}

/// Enabled rules that apply to the account (rule scope and the account's rule assignment), in evaluation order.
pub fn applicable_rules(rules: &[MailRule], account: &AccountSettings) -> Vec<Arc<MailRule>> {
    let mut result: Vec<&MailRule> = rules
        .iter()
        .filter(|r| r.is_enabled)
        .filter(|r| r.account_scope.is_empty() || r.account_scope.contains(&account.id))
        .filter(|r| account.rule_ids.is_empty() || account.rule_ids.contains(&r.id))
        .collect();
    result.sort_by_key(|r| (r.order, r.id));
    result.into_iter().map(|r| Arc::new(r.clone())).collect()
}

/// Beyond this bound patterns are compiled per evaluation; it only protects memory against generated rule sets.
const MAX_CACHED_PATTERNS: usize = 512;

/// The local rule engine.
#[derive(Default)]
pub struct RuleEvaluator {
    options: RuleEvaluatorOptions,
    patterns: Mutex<HashMap<(String, bool, bool), Arc<Compiled>>>,
}

enum Compiled {
    Regex(Box<fancy_regex::Regex>),
    Glob(Glob),
    Invalid(String),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum TriState {
    Unknown,
    False,
    True,
}
impl TriState {
    fn negate_if(self, negate: bool) -> Self {
        match (negate, self) {
            (true, Self::True) => Self::False,
            (true, Self::False) => Self::True,
            _ => self,
        }
    }
}
impl From<bool> for TriState {
    fn from(value: bool) -> Self {
        if value { Self::True } else { Self::False }
    }
}

struct Scope<'a> {
    rule: &'a MailRule,
    warnings: &'a mut Vec<RuleEvaluationWarning>,
}
impl Scope<'_> {
    fn warn(&mut self, kind: RuleWarningKind, message: String) {
        self.warnings.push(RuleEvaluationWarning { rule_id: self.rule.id, rule_name: self.rule.name.clone(), kind, message });
    }
}

impl RuleEvaluation for RuleEvaluator {
    fn evaluate(&self, rules: &[Arc<MailRule>], context: &RuleEvaluationContext<'_>) -> RuleEvaluationResult {
        let account = context.message.key.account_id;
        let mut ordered: Vec<&Arc<MailRule>> =
            rules.iter().filter(|r| r.is_enabled && (r.account_scope.is_empty() || r.account_scope.contains(&account))).collect();
        ordered.sort_by_key(|r| (r.order, r.id));

        let mut result = RuleEvaluationResult::default();
        let mut destructive_selected = false;
        for rule in ordered {
            let mut scope = Scope { rule, warnings: &mut result.warnings };
            if !self.has_leaf_condition(&rule.conditions, 1) {
                continue;
            }
            match self.evaluate_group(&rule.conditions, context, &mut scope, 1) {
                TriState::True => {}
                TriState::Unknown => {
                    result.undecided.push(rule.id);
                    continue;
                }
                TriState::False => continue,
            }
            let is_active = rule.mode == RuleExecutionMode::Active;
            let protects = rule.actions.iter().any(|a| a.kind == RuleActionKind::Protect);
            let (actions, selected) =
                select_actions(&mut scope, result.is_protected || protects, is_active && destructive_selected);
            if rule.stop_processing && !is_active {
                scope.warn(
                    RuleWarningKind::SimulatedStopProcessing,
                    "Simulation rule would stop processing of later rules.".into(),
                );
            }
            if is_active {
                result.effective_actions.extend(actions.iter().cloned());
                result.is_protected |= protects;
                destructive_selected |= selected;
            }
            result.matches.push(RuleMatch { rule: rule.clone(), actions, is_simulation: !is_active });
            if rule.stop_processing && is_active {
                break;
            }
        }
        result
    }
}

impl RuleEvaluator {
    /// An evaluator with other limits; fails when a limit is outside its valid range.
    pub fn with_options(options: RuleEvaluatorOptions) -> Result<Self, String> {
        options.validate()?;
        Ok(Self { options, patterns: Default::default() })
    }

    /// Too-deep groups count as conditions so that the evaluation reports them; they are unknown and never match.
    fn has_leaf_condition(&self, group: &RuleConditionGroup, depth: usize) -> bool {
        depth > self.options.max_condition_depth
            || !group.conditions.is_empty()
            || group.groups.iter().any(|g| self.has_leaf_condition(g, depth + 1))
    }

    fn evaluate_group(
        &self,
        group: &RuleConditionGroup,
        context: &RuleEvaluationContext<'_>,
        scope: &mut Scope<'_>,
        depth: usize,
    ) -> TriState {
        if depth > self.options.max_condition_depth {
            let max = self.options.max_condition_depth;
            scope.warn(
                RuleWarningKind::DepthExceeded,
                format!("Condition groups nested deeper than {max} levels are not evaluated."),
            );
            return TriState::Unknown;
        }
        // The value that decides the group regardless of the remaining children, and the value when no child decides.
        let (deciding, mut result) = match group.mode {
            RuleGroupMode::All => (TriState::False, TriState::True),
            RuleGroupMode::Any => (TriState::True, TriState::False),
        };
        for index in 0..group.conditions.len() + group.groups.len() {
            let child = match group.conditions.get(index) {
                Some(condition) => self.evaluate_condition(condition, context, scope),
                None => self.evaluate_group(&group.groups[index - group.conditions.len()], context, scope, depth + 1),
            };
            if child == deciding {
                result = child;
                break;
            }
            if child == TriState::Unknown {
                result = child;
            }
        }
        result.negate_if(group.negate)
    }

    fn evaluate_condition(
        &self,
        condition: &RuleCondition,
        context: &RuleEvaluationContext<'_>,
        scope: &mut Scope<'_>,
    ) -> TriState {
        let kind = field_kind(condition.field);
        if !is_operator_supported(kind, condition.operator) {
            scope.warn(
                RuleWarningKind::OperatorNotSupported,
                format!("Operator {:?} is not supported for field {:?}.", condition.operator, condition.field),
            );
            return TriState::Unknown;
        }
        match kind {
            FieldKind::Text => self.evaluate_text(condition, context, scope),
            FieldKind::Number => evaluate_number(condition, context, scope),
            FieldKind::Boolean => evaluate_boolean(condition, context.message),
        }
        .negate_if(condition.negate)
    }

    fn evaluate_text(&self, condition: &RuleCondition, context: &RuleEvaluationContext<'_>, scope: &mut Scope<'_>) -> TriState {
        let Some(values) = text_values(condition, context, scope) else { return TriState::Unknown };
        if is_pattern_operator(condition.operator) {
            return self.evaluate_pattern(condition, &values, scope);
        }
        let fold = |text: &str| {
            let text = normalize(text);
            if condition.case_sensitive { text.into_owned() } else { ordinal_fold(&text) }
        };
        let expected = fold(&condition.value);
        values
            .iter()
            .any(|value| {
                let value = fold(value);
                match condition.operator {
                    RuleOperator::Equals => value == expected,
                    RuleOperator::Contains => value.contains(&expected),
                    RuleOperator::StartsWith => value.starts_with(&expected),
                    _ => value.ends_with(&expected),
                }
            })
            .into()
    }

    fn evaluate_pattern(&self, condition: &RuleCondition, values: &[Cow<'_, str>], scope: &mut Scope<'_>) -> TriState {
        let max = self.options.max_pattern_length;
        let (operator, field) = (condition.operator, condition.field);
        if utf16_len(&condition.value) > max {
            scope.warn(
                RuleWarningKind::PatternTooLong,
                format!("{operator:?} pattern for field {field:?} is longer than {max} characters."),
            );
            return TriState::Unknown;
        }
        let compiled = self.compiled_pattern(condition);
        let mut result = TriState::False;
        for value in values {
            let value = normalize(value);
            let is_match = match &*compiled {
                Compiled::Invalid(error) => {
                    scope.warn(RuleWarningKind::InvalidPattern, format!("{operator:?} pattern for field {field:?}: {error}."));
                    return TriState::Unknown;
                }
                Compiled::Glob(glob) => glob.is_match(&value),
                Compiled::Regex(regex) => match regex.is_match(&*value) {
                    Ok(is_match) => is_match,
                    Err(_) => {
                        // The input is untrusted message content; it is deliberately not included in the warning.
                        scope.warn(
                            RuleWarningKind::RegexTimeout,
                            format!("{operator:?} pattern for field {field:?} exceeded the match limit."),
                        );
                        result = TriState::Unknown;
                        continue;
                    }
                },
            };
            if is_match {
                return TriState::True;
            }
        }
        result
    }

    fn compiled_pattern(&self, condition: &RuleCondition) -> Arc<Compiled> {
        let is_glob = condition.operator == RuleOperator::Wildcard;
        let key = (normalize(&condition.value).into_owned(), condition.case_sensitive, is_glob);
        let lock = || self.patterns.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(found) = lock().get(&key) {
            return found.clone();
        }
        let compiled = Arc::new(if is_glob {
            Compiled::Glob(Glob::new(&key.0, key.1))
        } else {
            match compile_regex(&key.0, !key.1, self.options.regex_backtrack_limit) {
                Ok(regex) => Compiled::Regex(Box::new(regex)),
                Err(error) => Compiled::Invalid(error.to_string()),
            }
        });
        let mut patterns = lock();
        if patterns.len() < MAX_CACHED_PATTERNS {
            patterns.insert(key, compiled.clone());
        }
        compiled
    }
}

fn select_actions(scope: &mut Scope<'_>, is_protected: bool, already_selected: bool) -> (Vec<RuleAction>, bool) {
    let rule = scope.rule;
    let mut selected = vec![];
    let mut destructive = false;
    for action in &rule.actions {
        let kind = action.kind;
        if kind == RuleActionKind::MoveToFolder && action.argument.as_deref().unwrap_or("").trim().is_empty() {
            scope.warn(RuleWarningKind::InvalidAction, "MoveToFolder has no target folder and was ignored.".into());
            continue;
        }
        // Marking is not destructive, but a protected message is never put up for deletion either.
        if kind == RuleActionKind::MarkForDeletion && is_protected {
            scope.warn(
                RuleWarningKind::DestructiveActionProtected,
                "MarkForDeletion was not applied: the message is protected.".into(),
            );
            continue;
        }
        if kind.is_destructive() {
            let refusal = if !rule.destructive_actions_authorized {
                Some((RuleWarningKind::DestructiveActionNotAuthorized, "destructive actions are not authorized for this rule"))
            } else if is_protected {
                Some((RuleWarningKind::DestructiveActionProtected, "the message is protected"))
            } else if already_selected || destructive {
                Some((RuleWarningKind::ConflictingDestructiveAction, "another destructive action was already selected"))
            } else {
                None
            };
            if let Some((warning, reason)) = refusal {
                scope.warn(warning, format!("{kind:?} was not applied: {reason}."));
                continue;
            }
            destructive = true;
        }
        selected.push(action.clone());
    }
    (selected, destructive)
}

/// The values to compare; `None` = unknown.
fn text_values<'a>(
    condition: &RuleCondition,
    context: &RuleEvaluationContext<'a>,
    scope: &mut Scope<'_>,
) -> Option<Vec<Cow<'a, str>>> {
    let message = context.message;
    let from = message.from.as_ref();
    match condition.field {
        RuleField::SenderAddress => from.map(|f| vec![f.address.as_str().into()]),
        RuleField::SenderDisplayName => from.map(|f| vec![f.display_name.as_deref().unwrap_or("").into()]),
        RuleField::SenderDomain => from.map(|f| vec![f.domain().into()]),
        RuleField::Subject => Some(vec![message.subject.as_str().into()]),
        RuleField::Recipient => Some(message.to.iter().map(|a| a.address.as_str().into()).collect()),
        RuleField::Body => context.plain_text_body.map(|b| vec![b.into()]),
        RuleField::Account => {
            let mut values: Vec<Cow<'a, str>> = vec![message.key.account_id.to_string().into()];
            values.extend(context.account_display_name.filter(|n| !n.is_empty()).map(Cow::from));
            Some(values)
        }
        RuleField::Folder => {
            (!message.folder_ids.is_empty()).then(|| message.folder_ids.iter().map(|f| f.as_str().into()).collect())
        }
        RuleField::Header => {
            let name = condition.header_name.as_deref().unwrap_or("").trim();
            if name.is_empty() {
                scope.warn(RuleWarningKind::MissingHeaderName, "Header condition has no header name.".into());
                return None;
            }
            // Header names are case-insensitive (RFC 5322).
            let values = message
                .headers
                .get(&name.to_lowercase())
                .or_else(|| message.headers.iter().find(|(key, _)| key.eq_ignore_ascii_case(name)).map(|(_, v)| v))?;
            (!values.is_empty()).then(|| values.iter().map(|v| v.as_str().into()).collect())
        }
        _ => None,
    }
}

fn evaluate_number(condition: &RuleCondition, context: &RuleEvaluationContext<'_>, scope: &mut Scope<'_>) -> TriState {
    let Some(expected) = parse_number(&condition.value) else {
        scope.warn(RuleWarningKind::InvalidNumber, format!("Value for numeric field {:?} is not an integer.", condition.field));
        return TriState::Unknown;
    };
    let actual = match condition.field {
        RuleField::SizeBytes => context.message.size_bytes,
        // Whole minutes since receipt (floored); negative when the server clock is ahead.
        RuleField::AgeMinutes => {
            context.message.received_utc.map(|received| (context.now_utc - received).num_milliseconds().div_euclid(60_000))
        }
        _ => None,
    };
    let Some(value) = actual else { return TriState::Unknown };
    match condition.operator {
        RuleOperator::Equals => value == expected,
        RuleOperator::GreaterThan => value > expected,
        RuleOperator::LessThan => value < expected,
        RuleOperator::GreaterOrEqual => value >= expected,
        _ => value <= expected,
    }
    .into()
}

fn evaluate_boolean(condition: &RuleCondition, message: &MessageSummary) -> TriState {
    let actual = match condition.field {
        RuleField::HasAttachments => message.has_attachments,
        RuleField::IsRead => message.is_read,
        _ => None,
    };
    actual.map_or(TriState::Unknown, |value| (value == (condition.operator == RuleOperator::IsTrue)).into())
}

// ----- Semantics shared with the validator ----------------------------------------------------------------------------

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum FieldKind {
    Text,
    Number,
    Boolean,
}

pub(super) fn field_kind(field: RuleField) -> FieldKind {
    match field {
        RuleField::SizeBytes | RuleField::AgeMinutes => FieldKind::Number,
        RuleField::HasAttachments | RuleField::IsRead => FieldKind::Boolean,
        _ => FieldKind::Text,
    }
}

pub(super) fn is_operator_supported(kind: FieldKind, operator: RuleOperator) -> bool {
    use RuleOperator::*;
    match kind {
        FieldKind::Text => matches!(operator, Equals | Contains | StartsWith | EndsWith | Wildcard | Regex),
        FieldKind::Number => matches!(operator, Equals | GreaterThan | LessThan | GreaterOrEqual | LessOrEqual),
        FieldKind::Boolean => matches!(operator, IsTrue | IsFalse),
    }
}

pub(super) fn is_pattern_operator(operator: RuleOperator) -> bool {
    matches!(operator, RuleOperator::Regex | RuleOperator::Wildcard)
}

pub(super) fn parse_number(value: &str) -> Option<i64> {
    value.trim().parse().ok()
}

pub(super) fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

/// Canonical composition, so that precomposed and decomposed diacritics compare equal.
pub(super) fn normalize(text: &str) -> Cow<'_, str> {
    if is_nfc(text) { text.into() } else { text.nfc().collect::<String>().into() }
}

/// Comparison key of a case-insensitive ordinal comparison (`StringComparison.OrdinalIgnoreCase`).
fn ordinal_fold(text: &str) -> String {
    // Long s is upper-cased to an ASCII letter by the mapping, but ordinal comparison keeps it distinct.
    if text.contains('\u{17F}') {
        text.split('\u{17F}').map(to_upper_invariant).collect::<Vec<_>>().join("\u{17F}")
    } else {
        to_upper_invariant(text)
    }
}

/// Anchored glob (`*` any run including line breaks, `?` one UTF-16 unit) without backtracking over earlier stars.
struct Glob {
    /// The literal parts between the stars; `None` = `?`.
    parts: Vec<Vec<Option<u16>>>,
    case_sensitive: bool,
}
impl Glob {
    fn new(pattern: &str, case_sensitive: bool) -> Self {
        let units = Self::units(pattern, case_sensitive);
        let parts = units
            .split(|u| *u == u16::from(b'*'))
            .map(|part| part.iter().map(|u| (*u != u16::from(b'?')).then_some(*u)).collect())
            .collect();
        Self { parts, case_sensitive }
    }

    fn units(text: &str, case_sensitive: bool) -> Vec<u16> {
        if case_sensitive { text.encode_utf16().collect() } else { ordinal_fold(text).encode_utf16().collect() }
    }

    fn is_match(&self, text: &str) -> bool {
        let units = Self::units(text, self.case_sensitive);
        let fits = |part: &[Option<u16>], at: &[u16]| part.iter().zip(at).all(|(p, u)| p.is_none_or(|p| p == *u));
        let (first, rest) = self.parts.split_first().expect("split always yields a part");
        let Some((last, middle)) = rest.split_last() else {
            return units.len() == first.len() && fits(first, &units);
        };
        if units.len() < first.len() + last.len() || !fits(first, &units) {
            return false;
        }
        let end = units.len() - last.len();
        if !fits(last, &units[end..]) {
            return false;
        }
        let mut position = first.len();
        for part in middle {
            // The leftmost occurrence leaves the most room for the following parts.
            let Some(offset) =
                (position..=end).take_while(|start| start + part.len() <= end).find(|start| fits(part, &units[*start..]))
            else {
                return false;
            };
            position = offset + part.len();
        }
        true
    }
}

/// Why a pattern cannot be used; never contains the pattern text.
#[derive(Debug, PartialEq, Eq)]
pub(super) struct PatternError {
    reason: &'static str,
    offset: Option<usize>,
}
impl fmt::Display for PatternError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.offset {
            Some(offset) => write!(f, "invalid regular expression ({} at offset {offset})", self.reason),
            None => write!(f, "invalid regular expression ({})", self.reason),
        }
    }
}

/// Compiles a pattern written for .NET (culture-invariant).
pub(super) fn compile_regex(
    pattern: &str,
    ignore_case: bool,
    backtrack_limit: usize,
) -> Result<fancy_regex::Regex, PatternError> {
    let translated = dotnet_regex::translate(pattern, ignore_case)?;
    fancy_regex::RegexBuilder::new(&translated)
        .case_insensitive(ignore_case)
        .backtrack_limit(backtrack_limit)
        .build()
        .map_err(|_| PatternError { reason: "UnsupportedOrTooComplex", offset: None })
}

/// Translates .NET regular expression syntax to the syntax of `fancy_regex`.
///
/// The syntaxes overlap, but the same text can mean different things (`$`, `[a&&b]`, `a++`, `\h`, `{,3}`, numbered
/// references next to named groups). Every construct is therefore parsed as .NET does and emitted in an unambiguous form;
/// what has no equivalent (balancing groups, conditionals, lone surrogates, rare named blocks) is refused, so a rule never
/// silently matches something else than before.
mod dotnet_regex {
    use super::PatternError;
    use std::fmt::Write as _;

    type Result<T> = std::result::Result<T, PatternError>;

    #[derive(Clone, Copy)]
    struct Options {
        ignore_case: bool,
        multiline: bool,
        dot_all: bool,
        explicit_capture: bool,
        extended: bool,
    }

    /// A translated piece that a quantifier can follow.
    struct Atom {
        text: String,
        zero_width: bool,
    }

    struct Parser<'a> {
        source: Vec<char>,
        position: usize,
        options: Options,
        base_ignore_case: bool,
        /// Groups in the order of their opening parentheses; `None` = unnamed.
        groups: Vec<Option<String>>,
        /// The complete list from the first pass; `None` during that pass, which accepts every reference.
        known: Option<&'a [Option<String>]>,
    }

    pub(super) fn translate(pattern: &str, ignore_case: bool) -> Result<String> {
        let run = |known: Option<&[Option<String>]>| {
            let mut parser = Parser {
                source: pattern.chars().collect(),
                position: 0,
                options: Options { ignore_case, multiline: false, dot_all: false, explicit_capture: false, extended: false },
                base_ignore_case: ignore_case,
                groups: vec![],
                known,
            };
            let atom = parser.alternation(0)?;
            if parser.peek().is_some() {
                return parser.fail("InsufficientOpeningParentheses");
            }
            Ok((atom.text, parser.groups))
        };
        let (_, groups) = run(None)?;
        run(Some(&groups)).map(|(text, _)| text)
    }

    fn is_word(c: char) -> bool {
        c.is_alphanumeric() || c == '_'
    }

    fn push_char(text: &mut String, c: char) {
        if c.is_alphanumeric() {
            text.push(c);
        } else {
            let _ = write!(text, "\\x{{{:X}}}", c as u32);
        }
    }

    /// `\w` of .NET: letters, non-spacing marks, decimal digits and connector punctuation.
    const WORD: &str = r"\p{L}\p{Mn}\p{Nd}\p{Pc}";

    const CATEGORIES: [&str; 36] = [
        "L", "Lu", "Ll", "Lt", "Lm", "Lo", "M", "Mn", "Mc", "Me", "N", "Nd", "Nl", "No", "P", "Pc", "Pd", "Ps", "Pe", "Pi", "Pf",
        "Po", "S", "Sm", "Sc", "Sk", "So", "Z", "Zs", "Zl", "Zp", "C", "Cc", "Cf", "Co", "Cn",
    ];

    const BLOCKS: [(&str, char, char); 21] = [
        ("IsBasicLatin", '\u{0}', '\u{7F}'),
        ("IsLatin-1Supplement", '\u{80}', '\u{FF}'),
        ("IsLatinExtended-A", '\u{100}', '\u{17F}'),
        ("IsLatinExtended-B", '\u{180}', '\u{24F}'),
        ("IsGreek", '\u{370}', '\u{3FF}'),
        ("IsGreekandCoptic", '\u{370}', '\u{3FF}'),
        ("IsCyrillic", '\u{400}', '\u{4FF}'),
        ("IsCyrillicSupplement", '\u{500}', '\u{52F}'),
        ("IsArmenian", '\u{530}', '\u{58F}'),
        ("IsHebrew", '\u{590}', '\u{5FF}'),
        ("IsArabic", '\u{600}', '\u{6FF}'),
        ("IsDevanagari", '\u{900}', '\u{97F}'),
        ("IsThai", '\u{E00}', '\u{E7F}'),
        ("IsGeorgian", '\u{10A0}', '\u{10FF}'),
        ("IsLatinExtendedAdditional", '\u{1E00}', '\u{1EFF}'),
        ("IsGeneralPunctuation", '\u{2000}', '\u{206F}'),
        ("IsCurrencySymbols", '\u{20A0}', '\u{20CF}'),
        ("IsHiragana", '\u{3040}', '\u{309F}'),
        ("IsKatakana", '\u{30A0}', '\u{30FF}'),
        ("IsCJKUnifiedIdeographs", '\u{4E00}', '\u{9FFF}'),
        ("IsHangulSyllables", '\u{AC00}', '\u{D7AF}'),
    ];

    impl Parser<'_> {
        fn fail<T>(&self, reason: &'static str) -> Result<T> {
            Err(PatternError { reason, offset: Some(self.position) })
        }
        fn peek(&self) -> Option<char> {
            self.peek_at(0)
        }
        fn peek_at(&self, offset: usize) -> Option<char> {
            self.source.get(self.position + offset).copied()
        }
        fn next(&mut self) -> Option<char> {
            let c = self.peek()?;
            self.position += 1;
            Some(c)
        }
        fn eat(&mut self, expected: char) -> bool {
            let found = self.peek() == Some(expected);
            self.position += usize::from(found);
            found
        }
        fn starts_with(&self, text: &str) -> bool {
            text.chars().enumerate().all(|(i, c)| self.peek_at(i) == Some(c))
        }

        /// Text whose meaning depends on the case option at this point.
        fn cased(&self, text: String) -> String {
            match (self.options.ignore_case, self.base_ignore_case) {
                (true, false) => format!("(?i:{text})"),
                (false, true) => format!("(?-i:{text})"),
                _ => text,
            }
        }

        /// Skips comments and, with the `x` option, white space.
        fn skip_blank(&mut self) -> Result<()> {
            loop {
                if self.starts_with("(?#") {
                    while let Some(c) = self.next() {
                        if c == ')' {
                            break;
                        }
                        if self.peek().is_none() {
                            return self.fail("UnterminatedComment");
                        }
                    }
                } else if self.options.extended && self.peek() == Some('#') {
                    while self.peek().is_some_and(|c| c != '\n') {
                        self.position += 1;
                    }
                } else if self.options.extended && self.peek().is_some_and(char::is_whitespace) {
                    self.position += 1;
                } else {
                    return Ok(());
                }
            }
        }

        fn alternation(&mut self, depth: usize) -> Result<Atom> {
            if depth > 100 {
                return self.fail("NestedTooDeeply");
            }
            let mut result = Atom { text: String::new(), zero_width: true };
            loop {
                self.skip_blank()?;
                match self.peek() {
                    None | Some(')') => return Ok(result),
                    Some('|') => {
                        self.position += 1;
                        result.text.push('|');
                        continue;
                    }
                    Some('*' | '+' | '?') => return self.fail("QuantifierAfterNothing"),
                    Some('{') if self.interval().is_some() => return self.fail("QuantifierAfterNothing"),
                    _ => {}
                }
                let Some(atom) = self.atom(depth)? else { continue };
                self.skip_blank()?;
                match self.quantifier()? {
                    None => {
                        result.zero_width &= atom.zero_width;
                        result.text.push_str(&atom.text);
                    }
                    // Repeating something without width is the same as having it once, or optionally.
                    Some((0, ..)) if atom.zero_width => {
                        let _ = write!(result.text, "(?:{}|)", atom.text);
                    }
                    Some(_) if atom.zero_width => result.text.push_str(&atom.text),
                    Some((min, max, lazy)) => {
                        result.zero_width = false;
                        result.text.push_str(&atom.text);
                        let _ = match (min, max) {
                            (0, None) => write!(result.text, "*"),
                            (1, None) => write!(result.text, "+"),
                            (0, Some(1)) => write!(result.text, "?"),
                            (_, None) => write!(result.text, "{{{min},}}"),
                            (_, Some(max)) => write!(result.text, "{{{min},{max}}}"),
                        };
                        if lazy {
                            result.text.push('?');
                        }
                    }
                }
            }
        }

        /// `{n}`, `{n,}` or `{n,m}` at the current position with its length; anything else is literal text.
        fn interval(&self) -> Option<(Option<u32>, Option<Option<u32>>, usize)> {
            let mut offset = 1;
            let number = |offset: &mut usize| {
                let mut digits = String::new();
                while let Some(c) = self.peek_at(*offset).filter(char::is_ascii_digit) {
                    digits.push(c);
                    *offset += 1;
                }
                digits
            };
            // Too large for .NET (Int32) = `None` inside.
            let parse = |digits: &str| digits.parse::<i32>().ok().map(|n| n as u32);
            let min = number(&mut offset);
            if min.is_empty() {
                return None;
            }
            let max = if self.peek_at(offset) == Some(',') {
                offset += 1;
                let max = number(&mut offset);
                if max.is_empty() { None } else { Some(parse(&max)) }
            } else {
                Some(parse(&min))
            };
            (self.peek_at(offset) == Some('}')).then_some((parse(&min), max, offset + 1))
        }

        /// (minimum, maximum, lazy)
        fn quantifier(&mut self) -> Result<Option<(u32, Option<u32>, bool)>> {
            let (min, max) = match self.peek() {
                Some('*') => (0, None),
                Some('+') => (1, None),
                Some('?') => (0, Some(1)),
                Some('{') => match self.interval() {
                    None => return Ok(None),
                    Some((None, ..) | (_, Some(None), _)) => return self.fail("QuantifierOrCaptureGroupOutOfRange"),
                    Some((Some(min), max, length)) => {
                        self.position += length - 1;
                        (min, max.flatten())
                    }
                },
                _ => return Ok(None),
            };
            self.position += 1;
            if max.is_some_and(|max| max < min) {
                return self.fail("ReversedQuantifierRange");
            }
            self.skip_blank()?;
            let lazy = self.eat('?');
            self.skip_blank()?;
            let another = match self.peek() {
                Some('*' | '+' | '?') => true,
                Some('{') => self.interval().is_some(),
                _ => false,
            };
            if another { self.fail("NestedQuantifiersNotParenthesized") } else { Ok(Some((min, max, lazy))) }
        }

        /// `None` = an option setting such as `(?i)`.
        fn atom(&mut self, depth: usize) -> Result<Option<Atom>> {
            let zero = |text: &str| Ok(Some(Atom { text: text.into(), zero_width: true }));
            let text = match self.next() {
                Some('^') => return zero(if self.options.multiline { "(?m:^)" } else { r"\A" }),
                Some('$') => return zero(if self.options.multiline { "(?m:$)" } else { r"(?=\n?\z)" }),
                Some('.') => String::from(if self.options.dot_all { "(?s:.)" } else { r"[^\n]" }),
                Some('[') => {
                    let class = self.class(0)?;
                    self.cased(class)
                }
                Some('(') => return self.group(depth),
                Some('\\') => return self.escape().map(Some),
                Some(c) => self.literal(c),
                None => String::new(),
            };
            Ok(Some(Atom { text, zero_width: false }))
        }

        fn literal(&self, c: char) -> String {
            let mut text = String::new();
            push_char(&mut text, c);
            if c.is_alphabetic() { self.cased(text) } else { text }
        }

        fn group(&mut self, depth: usize) -> Result<Option<Atom>> {
            let mut lookaround = false;
            let saved = self.options;
            let prefix = if !self.eat('?') {
                if self.options.explicit_capture {
                    "(?:"
                } else {
                    self.groups.push(None);
                    "("
                }
            } else {
                match self.next() {
                    Some(':') => "(?:",
                    Some('>') => "(?>",
                    Some('=') => {
                        lookaround = true;
                        "(?="
                    }
                    Some('!') => {
                        lookaround = true;
                        "(?!"
                    }
                    Some('<') if self.eat('=') => {
                        lookaround = true;
                        "(?<="
                    }
                    Some('<') if self.eat('!') => {
                        lookaround = true;
                        "(?<!"
                    }
                    Some(open @ ('<' | '\'')) => {
                        let name = self.name();
                        if self.peek() == Some('-') {
                            return self.fail("BalancingGroupNotSupported");
                        }
                        let starts_with_digit = name.starts_with(|c: char| c.is_ascii_digit());
                        if name.is_empty()
                            || (starts_with_digit && !name.bytes().all(|b| b.is_ascii_digit()))
                            || !self.eat(if open == '<' { '>' } else { '\'' })
                        {
                            return self.fail("CaptureGroupNameInvalid");
                        }
                        self.groups.push(Some(name));
                        "("
                    }
                    Some('(') => return self.fail("ConditionalNotSupported"),
                    Some(')') | None => return self.fail("InvalidGroupingConstruct"),
                    Some(_) => {
                        self.position -= 1;
                        self.inline_options()?;
                        if self.eat(')') {
                            // Applies up to the end of the enclosing group.
                            return Ok(None);
                        }
                        if !self.eat(':') {
                            return self.fail("InvalidGroupingConstruct");
                        }
                        "(?:"
                    }
                }
            };
            let inner = self.alternation(depth + 1)?;
            if !self.eat(')') {
                return self.fail("InsufficientClosingParentheses");
            }
            self.options = saved;
            Ok(Some(Atom { text: format!("{prefix}{})", inner.text), zero_width: lookaround || inner.zero_width }))
        }

        fn name(&mut self) -> String {
            let mut name = String::new();
            while let Some(c) = self.peek().filter(|c| is_word(*c)) {
                name.push(c);
                self.position += 1;
            }
            name
        }

        fn inline_options(&mut self) -> Result<()> {
            let mut enable = true;
            loop {
                match self.peek() {
                    Some('-') => enable = false,
                    Some('+') => enable = true,
                    Some('i' | 'I') => self.options.ignore_case = enable,
                    Some('m' | 'M') => self.options.multiline = enable,
                    Some('s' | 'S') => self.options.dot_all = enable,
                    Some('n' | 'N') => self.options.explicit_capture = enable,
                    Some('x' | 'X') => self.options.extended = enable,
                    _ => return Ok(()),
                }
                self.position += 1;
            }
        }

        fn escape(&mut self) -> Result<Atom> {
            let atom = |text: String| Ok(Atom { text, zero_width: false });
            let zero = |text: &str| Ok(Atom { text: text.into(), zero_width: true });
            let Some(c) = self.next() else { return self.fail("UnescapedEndingBackslash") };
            match c {
                'b' => zero(r"\b"),
                'B' => zero(r"\B"),
                'A' | 'G' => zero(r"\A"),
                'z' => zero(r"\z"),
                'Z' => zero(r"(?=\n?\z)"),
                'w' => atom(format!("[{WORD}]")),
                'W' => atom(format!("[^{WORD}]")),
                's' => atom(r"\s".into()),
                'S' => atom(r"\S".into()),
                'd' => atom(r"\p{Nd}".into()),
                'D' => atom(r"[^\p{Nd}]".into()),
                'p' | 'P' => {
                    let property = self.property(c == 'P')?;
                    atom(self.cased(format!("[{property}]")))
                }
                'k' | '<' | '\'' => {
                    let start = self.position;
                    let close = match c {
                        '<' => '>',
                        '\'' => '\'',
                        _ if self.eat('<') => '>',
                        _ if self.eat('\'') => '\'',
                        _ => return self.fail("MalformedNamedReference"),
                    };
                    let name = self.name();
                    if !name.is_empty() && self.eat(close) {
                        return self.reference(&name).and_then(atom);
                    }
                    if c == 'k' {
                        return self.fail("MalformedNamedReference");
                    }
                    self.position = start;
                    atom(self.literal(c))
                }
                '1'..='9' => {
                    let start = self.position - 1;
                    let mut digits = String::from(c);
                    while let Some(d) = self.peek().filter(char::is_ascii_digit) {
                        digits.push(d);
                        self.position += 1;
                    }
                    if self.has_numbered_names()
                        || self.known.is_none()
                        || digits.parse().is_ok_and(|n: usize| n <= self.capture_count())
                    {
                        return self.reference(&digits).and_then(atom);
                    }
                    if digits.len() == 1 {
                        return self.fail("UndefinedNumberedReference");
                    }
                    self.position = start + 1;
                    let c = self.char_escape(c)?;
                    atom(self.literal(c))
                }
                _ => {
                    let c = self.char_escape(c)?;
                    atom(self.literal(c))
                }
            }
        }

        fn distinct_names(&self) -> Vec<&str> {
            let mut names: Vec<&str> = vec![];
            for name in self.known.unwrap_or(&[]).iter().flatten() {
                if !names.contains(&name.as_str()) {
                    names.push(name);
                }
            }
            names
        }

        fn has_numbered_names(&self) -> bool {
            self.known.unwrap_or(&[]).iter().flatten().any(|name| name.starts_with(|c: char| c.is_ascii_digit()))
        }

        fn capture_count(&self) -> usize {
            self.known.unwrap_or(&[]).iter().filter(|g| g.is_none()).count() + self.distinct_names().len()
        }

        /// A back reference by name or number. .NET numbers the unnamed groups first and the named ones after them.
        fn reference(&self, name: &str) -> Result<String> {
            let Some(groups) = self.known else { return Ok(String::new()) };
            if self.has_numbered_names() {
                return self.fail("NumberedGroupNotSupported");
            }
            let position = if name.starts_with(|c: char| c.is_ascii_digit()) {
                let unnamed: Vec<usize> = (0..groups.len()).filter(|i| groups[*i].is_none()).collect();
                let number: usize = name.parse().unwrap_or(0);
                match number.checked_sub(1) {
                    Some(index) if index < unnamed.len() => Some(unnamed[index]),
                    Some(index) => self
                        .distinct_names()
                        .get(index - unnamed.len())
                        .and_then(|name| groups.iter().position(|g| g.as_deref() == Some(name))),
                    None => None,
                }
            } else {
                groups.iter().position(|g| g.as_deref() == Some(name))
            };
            let Some(position) = position else { return self.fail("UndefinedReference") };
            if groups[position].is_some() && groups.iter().filter(|g| **g == groups[position]).count() > 1 {
                return self.fail("ReferenceToRepeatedNameNotSupported");
            }
            Ok(self.cased(format!("(?:\\{})", position + 1)))
        }

        /// The content of a class for `\p{..}` or `\P{..}`.
        fn property(&mut self, negated: bool) -> Result<String> {
            if !self.eat('{') {
                return self.fail("InvalidUnicodePropertyEscape");
            }
            let mut name = String::new();
            while let Some(c) = self.peek().filter(|c| is_word(*c) || *c == '-') {
                name.push(c);
                self.position += 1;
            }
            if !self.eat('}') {
                return self.fail("InvalidUnicodePropertyEscape");
            }
            let content = if CATEGORIES.contains(&name.as_str()) {
                format!("\\p{{{name}}}")
            } else if let Some((_, first, last)) = BLOCKS.iter().find(|b| b.0 == name) {
                format!("\\x{{{:X}}}-\\x{{{:X}}}", *first as u32, *last as u32)
            } else {
                return self.fail("UnknownUnicodeProperty");
            };
            Ok(if negated { format!("[^{content}]") } else { content })
        }

        fn hex(&mut self, digits: usize) -> Result<u32> {
            let mut value = 0;
            for _ in 0..digits {
                let Some(digit) = self.next().and_then(|c| c.to_digit(16)) else {
                    return self.fail("InsufficientOrInvalidHexDigits");
                };
                value = value * 16 + digit;
            }
            Ok(value)
        }

        /// The character of an escape; `first` was already read.
        fn char_escape(&mut self, first: char) -> Result<char> {
            let code = match first {
                '0'..='7' => {
                    let mut value = first as u32 - '0' as u32;
                    for _ in 0..2 {
                        let Some(digit) = self.peek().and_then(|c| c.to_digit(8)) else { break };
                        value = value * 8 + digit;
                        self.position += 1;
                    }
                    value & 0xFF
                }
                'x' => self.hex(2)?,
                'u' => {
                    let mut value = self.hex(4)?;
                    if (0xD800..0xDC00).contains(&value) && self.starts_with("\\u") {
                        self.position += 2;
                        let low = self.hex(4)?;
                        if !(0xDC00..0xE000).contains(&low) {
                            return self.fail("SurrogateNotSupported");
                        }
                        value = 0x10000 + ((value - 0xD800) << 10) + (low - 0xDC00);
                    }
                    value
                }
                'a' => 7,
                'b' => 8,
                'e' => 0x1B,
                'f' => 0x0C,
                'n' => 0x0A,
                'r' => 0x0D,
                't' => 0x09,
                'v' => 0x0B,
                'c' => {
                    let Some(control) = self.next() else { return self.fail("MissingControlCharacter") };
                    match (control.to_ascii_uppercase() as u32).checked_sub('@' as u32) {
                        Some(code) if code < 0x20 => code,
                        _ => return self.fail("UnrecognizedControlCharacter"),
                    }
                }
                _ if is_word(first) => return self.fail("UnrecognizedEscape"),
                _ => first as u32,
            };
            char::from_u32(code).map_or_else(|| self.fail("SurrogateNotSupported"), Ok)
        }

        /// A character class; the opening bracket was already read.
        fn class(&mut self, depth: usize) -> Result<String> {
            if depth > 20 {
                return self.fail("NestedTooDeeply");
            }
            let negated = self.eat('^');
            let mut items = String::new();
            let mut subtraction = None;
            let mut range_start: Option<char> = None;
            let mut first = true;
            loop {
                let is_first = std::mem::take(&mut first);
                let Some(mut c) = self.next() else { return self.fail("UnterminatedBracket") };
                let mut translated = false;
                if c == ']' && !is_first {
                    break;
                }
                if c == '\\' && self.peek().is_some() {
                    c = self.next().unwrap_or(c);
                    if matches!(c, 'd' | 'D' | 's' | 'S' | 'w' | 'W' | 'p' | 'P') {
                        if range_start.is_some() {
                            return self.fail("ShorthandClassInCharacterRange");
                        }
                        match c {
                            'd' => items.push_str(r"\p{Nd}"),
                            'D' => items.push_str(r"[^\p{Nd}]"),
                            's' => items.push_str(r"\s"),
                            'S' => items.push_str(r"\S"),
                            'w' => items.push_str(WORD),
                            'W' => {
                                let _ = write!(items, "[^{WORD}]");
                            }
                            _ => items.push_str(&self.property(c == 'P')?),
                        }
                        continue;
                    }
                    translated = true;
                    if c != '-' {
                        c = self.char_escape(c)?;
                    }
                }
                let subtract = if let Some(start) = range_start.take() {
                    if c == '[' && !translated {
                        // `a-[...]` is not a range but the start of a subtraction.
                        push_char(&mut items, start);
                        true
                    } else {
                        if start > c {
                            return self.fail("ReversedCharacterRange");
                        }
                        push_char(&mut items, start);
                        items.push('-');
                        push_char(&mut items, c);
                        false
                    }
                } else if self.peek() == Some('-') && self.peek_at(1).is_some_and(|next| next != ']') && !(translated && c == '-')
                {
                    range_start = Some(c);
                    self.position += 1;
                    false
                } else if c == '-' && !translated && !is_first && self.eat('[') {
                    true
                } else {
                    push_char(&mut items, c);
                    false
                };
                if subtract {
                    subtraction = Some(self.class(depth + 1)?);
                    if self.peek().is_some_and(|c| c != ']') {
                        return self.fail("ExclusionGroupNotLast");
                    }
                }
            }
            let base = format!("[{}{items}]", if negated { "^" } else { "" });
            Ok(match subtraction {
                Some(excluded) => format!("[{base}--{excluded}]"),
                None => base,
            })
        }
    }
}

#[cfg(test)]
pub(super) mod testing {
    use super::super::*;
    use crate::{accounts::AccountId, messages::*};
    use chrono::TimeDelta;

    pub fn account() -> AccountId {
        AccountId(Uuid::from_u128(0x11111111_1111_1111_1111_111111111111))
    }
    pub fn other_account() -> AccountId {
        AccountId(Uuid::from_u128(0x22222222_2222_2222_2222_222222222222))
    }
    pub fn now() -> DateTime<Utc> {
        "2026-12-09T12:00:00Z".parse().unwrap()
    }
    pub fn address(name: Option<&str>, address: &str) -> MailAddress {
        MailAddress { display_name: name.map(Into::into), address: address.into() }
    }
    pub fn message() -> MessageSummary {
        MessageSummary {
            folder_ids: vec!["INBOX".into()],
            subject: "Quarterly report".into(),
            from: Some(address(Some("Alice Example"), "alice@example.com")),
            to: vec![address(Some("Bob"), "bob@contoso.org"), address(None, "carol@fabrikam.net")],
            received_utc: Some(now() - TimeDelta::minutes(90)),
            size_bytes: Some(2048),
            is_read: Some(false),
            has_attachments: Some(true),
            headers: [
                ("x-spam-flag".to_owned(), vec!["NO".to_owned()]),
                ("received".to_owned(), vec!["from a.example".to_owned(), "from b.example".to_owned()]),
            ]
            .into(),
            ..MessageSummary::new(MessageKey::new(account(), "uid-1"))
        }
    }
    pub fn context(message: &MessageSummary) -> RuleEvaluationContext<'_> {
        RuleEvaluationContext { message, now_utc: now(), plain_text_body: None, account_display_name: None }
    }
    pub fn condition(field: RuleField, operator: RuleOperator, value: &str) -> RuleCondition {
        RuleCondition { field, operator, value: value.into(), header_name: None, case_sensitive: false, negate: false }
    }
    pub fn negated(condition: RuleCondition) -> RuleCondition {
        RuleCondition { negate: !condition.negate, ..condition }
    }
    pub fn subject_contains(value: &str) -> RuleCondition {
        condition(RuleField::Subject, RuleOperator::Contains, value)
    }
    pub fn group(mode: RuleGroupMode, conditions: &[RuleCondition]) -> RuleConditionGroup {
        RuleConditionGroup { mode, conditions: conditions.to_vec(), ..Default::default() }
    }
    /// An active rule that highlights.
    pub fn rule(condition: RuleCondition) -> MailRule {
        MailRule {
            mode: RuleExecutionMode::Active,
            conditions: group(RuleGroupMode::All, &[condition]),
            actions: vec![highlight("#FF0000")],
            ..MailRule::new(Uuid::new_v4(), "rule")
        }
    }
    pub fn action(kind: RuleActionKind, argument: Option<&str>) -> RuleAction {
        RuleAction { kind, argument: argument.map(Into::into) }
    }
    pub fn highlight(color: &str) -> RuleAction {
        action(RuleActionKind::Highlight, Some(color))
    }
    pub fn trash() -> RuleAction {
        action(RuleActionKind::MoveToTrash, None)
    }
    pub fn protect() -> RuleAction {
        action(RuleActionKind::Protect, None)
    }
    pub fn move_to(folder: Option<&str>) -> RuleAction {
        action(RuleActionKind::MoveToFolder, folder)
    }
}

#[cfg(test)]
mod tests {
    use super::super::MailRule;
    use super::testing::*;
    use super::*;
    use crate::accounts::MailProtocol;
    use uuid::Uuid;

    /// Backtracks for real: the back reference keeps the pattern off the linear engine.
    const EVIL: &str = r"^(a+)+\1b$";
    const EVIL_INPUT: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!";

    fn evaluate_with(
        evaluator: &RuleEvaluator,
        rules: Vec<MailRule>,
        context: &RuleEvaluationContext<'_>,
    ) -> RuleEvaluationResult {
        evaluator.evaluate(&rules.into_iter().map(Arc::new).collect::<Vec<_>>(), context)
    }
    fn evaluate(rules: Vec<MailRule>) -> RuleEvaluationResult {
        evaluate_with(&RuleEvaluator::default(), rules, &context(&message()))
    }
    fn check_in(c: RuleCondition, context: &RuleEvaluationContext<'_>) -> (bool, Vec<RuleEvaluationWarning>) {
        let result = evaluate_with(&RuleEvaluator::default(), vec![rule(c)], context);
        (result.matches.len() == 1, result.warnings)
    }
    fn matches_message(c: RuleCondition, message: &MessageSummary) -> bool {
        check_in(c, &context(message)).0
    }
    fn matches(c: RuleCondition) -> bool {
        matches_message(c, &message())
    }
    fn with_subject(subject: &str) -> MessageSummary {
        MessageSummary { subject: subject.into(), ..message() }
    }
    fn kinds(actions: &[RuleAction]) -> Vec<RuleActionKind> {
        actions.iter().map(|a| a.kind).collect()
    }
    fn names(result: &RuleEvaluationResult) -> Vec<&str> {
        result.matches.iter().map(|m| m.rule.name.as_str()).collect()
    }
    fn count(result: &RuleEvaluationResult, kind: RuleWarningKind) -> usize {
        result.warnings.iter().filter(|w| w.kind == kind).count()
    }
    fn always() -> RuleCondition {
        subject_contains("Quarterly")
    }
    fn never() -> RuleCondition {
        subject_contains("Invoice")
    }
    /// Unknown for a message without a size.
    fn unknown() -> RuleCondition {
        condition(RuleField::SizeBytes, RuleOperator::GreaterThan, "0")
    }
    fn acting(order: i32, authorized: bool, actions: Vec<RuleAction>) -> MailRule {
        MailRule { order, destructive_actions_authorized: authorized, actions, ..rule(always()) }
    }
    fn simulated(rule: MailRule) -> MailRule {
        MailRule { mode: RuleExecutionMode::Simulation, ..rule }
    }
    fn negated_group(group: RuleConditionGroup) -> RuleConditionGroup {
        RuleConditionGroup { negate: true, ..group }
    }
    fn group_matches(group: RuleConditionGroup) -> bool {
        let m = MessageSummary { size_bytes: None, ..message() };
        let r = MailRule { conditions: group, ..rule(always()) };
        !evaluate_with(&RuleEvaluator::default(), vec![r], &context(&m)).matches.is_empty()
    }

    // ----- Fields -----

    #[test]
    fn sender_address_supports_all_text_operators() {
        use RuleOperator::*;
        for (op, value, expected) in [
            (Equals, "alice@example.com", true),
            (Equals, "alice@example", false),
            (Contains, "@exam", true),
            (StartsWith, "alice@", true),
            (StartsWith, "bob", false),
            (EndsWith, ".com", true),
            (EndsWith, ".org", false),
            (Wildcard, "*@example.???", true),
            (Wildcard, "*@example.??", false),
            (Regex, r"^alice@.+\.com$", true),
            (Regex, "^bob", false),
        ] {
            assert_eq!(matches(condition(RuleField::SenderAddress, op, value)), expected, "{op:?} {value}");
        }
    }

    #[test]
    fn sender_display_name_and_domain() {
        assert!(matches(condition(RuleField::SenderDisplayName, RuleOperator::Equals, "alice example")));
        assert!(!matches(condition(RuleField::SenderDisplayName, RuleOperator::Equals, "Alice")));
        assert!(matches(condition(RuleField::SenderDomain, RuleOperator::Equals, "EXAMPLE.COM")));
        assert!(!matches(condition(RuleField::SenderDomain, RuleOperator::Equals, "alice@example.com")));
        // A missing display name is empty, not unknown.
        let m = MessageSummary { from: Some(address(None, "x@example.com")), ..message() };
        assert!(matches_message(condition(RuleField::SenderDisplayName, RuleOperator::Equals, ""), &m));
        assert!(matches_message(negated(condition(RuleField::SenderDisplayName, RuleOperator::Contains, "Alice")), &m));
    }

    #[test]
    fn missing_sender_is_unknown_even_when_negated() {
        let m = MessageSummary { from: None, ..message() };
        for field in [RuleField::SenderAddress, RuleField::SenderDisplayName, RuleField::SenderDomain] {
            let c = condition(field, RuleOperator::Contains, "x");
            assert!(!matches_message(c.clone(), &m) && !matches_message(negated(c), &m));
        }
    }

    #[test]
    fn subject_matches() {
        assert!(matches(subject_contains("REPORT")) && !matches(subject_contains("invoice")));
    }

    #[test]
    fn recipient_matches_any_and_no_recipients_is_false_not_unknown() {
        let c = |op, value| condition(RuleField::Recipient, op, value);
        assert!(matches(c(RuleOperator::EndsWith, "@fabrikam.net")));
        assert!(matches(c(RuleOperator::StartsWith, "bob@")));
        assert!(!matches(c(RuleOperator::Contains, "dave")));
        assert!(!matches(negated(c(RuleOperator::StartsWith, "bob@"))));
        assert!(matches(negated(c(RuleOperator::Contains, "dave"))));
        let m = MessageSummary { to: vec![], ..message() };
        assert!(!matches_message(c(RuleOperator::Contains, "a"), &m));
        assert!(matches_message(negated(c(RuleOperator::Contains, "a")), &m));
    }

    #[test]
    fn size_numeric_operators() {
        use RuleOperator::*;
        for (op, value, expected) in [
            (Equals, "2048", true),
            (Equals, "2047", false),
            (GreaterThan, "2047", true),
            (GreaterThan, "2048", false),
            (GreaterOrEqual, "2048", true),
            (LessThan, "2049", true),
            (LessThan, "2048", false),
            (LessOrEqual, "2048", true),
            (LessOrEqual, " 2047 ", false),
        ] {
            assert_eq!(matches(condition(RuleField::SizeBytes, op, value)), expected, "{op:?} {value}");
        }
        let m = MessageSummary { size_bytes: None, ..message() };
        assert!(!matches_message(unknown(), &m) && !matches_message(negated(unknown()), &m));
    }

    #[test]
    fn numeric_value_that_is_not_an_integer_is_unknown_with_warning() {
        for value in ["1e3", "1,000", "abc", "", "99999999999999999999"] {
            let c = condition(RuleField::SizeBytes, RuleOperator::GreaterThan, value);
            let (matched, warnings) = check_in(c.clone(), &context(&message()));
            assert!(!matched && warnings.iter().any(|w| w.kind == RuleWarningKind::InvalidNumber), "{value}");
            assert!(!matches(negated(c)));
        }
    }

    #[test]
    fn age_minutes_is_floored_and_unknown_without_receive_time() {
        let age = |op, value| condition(RuleField::AgeMinutes, op, value);
        assert!(matches(age(RuleOperator::Equals, "90")));
        assert!(matches(age(RuleOperator::GreaterThan, "60")));
        assert!(!matches(age(RuleOperator::GreaterThan, "90")));
        let at = |received_utc| MessageSummary { received_utc, ..message() };
        assert!(matches_message(age(RuleOperator::Equals, "1"), &at(Some(now() - chrono::TimeDelta::seconds(119)))));
        assert!(matches_message(age(RuleOperator::Equals, "-1"), &at(Some(now() + chrono::TimeDelta::seconds(1)))));
        let c = age(RuleOperator::GreaterThan, "0");
        assert!(!matches_message(c.clone(), &at(None)) && !matches_message(negated(c), &at(None)));
    }

    #[test]
    fn header_matches_any_value_and_missing_header_is_unknown() {
        let c = |name: Option<&str>, value: &str| RuleCondition {
            header_name: name.map(Into::into),
            ..condition(RuleField::Header, RuleOperator::Contains, value)
        };
        assert!(matches(c(Some("X-Spam-FLAG"), "no")));
        assert!(matches(c(Some(" Received "), "b.example")));
        assert!(!matches(c(Some("Received"), "c.example")));
        assert!(!matches(c(Some("List-Id"), "x")) && !matches(negated(c(Some("List-Id"), "x"))));
        let mut m = message();
        m.headers = [("List-Id".to_owned(), vec!["news.example".to_owned()])].into();
        assert!(matches_message(c(Some("LIST-ID"), "news.example"), &m));
        let (matched, warnings) = check_in(negated(c(None, "x")), &context(&message()));
        assert!(!matched && warnings.iter().any(|w| w.kind == RuleWarningKind::MissingHeaderName));
    }

    #[test]
    fn body_is_unknown_until_retrieved() {
        let c = |op, value| condition(RuleField::Body, op, value);
        assert!(!matches(c(RuleOperator::Contains, "secret")) && !matches(negated(c(RuleOperator::Contains, "secret"))));
        let m = message();
        let context = RuleEvaluationContext { plain_text_body: Some("Hello\nPlease find the invoice attached."), ..context(&m) };
        assert!(check_in(c(RuleOperator::Contains, "INVOICE"), &context).0);
        assert!(check_in(c(RuleOperator::Wildcard, "hello*attached."), &context).0);
        assert!(!check_in(c(RuleOperator::Contains, "refund"), &context).0);
    }

    #[test]
    fn boolean_fields() {
        use RuleOperator::{IsFalse, IsTrue};
        for (field, op, expected) in [
            (RuleField::HasAttachments, IsTrue, true),
            (RuleField::HasAttachments, IsFalse, false),
            (RuleField::IsRead, IsTrue, false),
            (RuleField::IsRead, IsFalse, true),
        ] {
            assert_eq!(matches(condition(field, op, "")), expected);
            let m = MessageSummary { has_attachments: None, is_read: None, ..message() };
            let c = condition(field, op, "");
            assert!(!matches_message(c.clone(), &m) && !matches_message(negated(c), &m));
        }
    }

    #[test]
    fn account_matches_id_or_display_name() {
        let c = |value: &str| condition(RuleField::Account, RuleOperator::Equals, value);
        assert!(matches(c(&account().to_string())) && !matches(c("Work")));
        let m = message();
        assert!(check_in(c("work"), &RuleEvaluationContext { account_display_name: Some("Work"), ..context(&m) }).0);
    }

    #[test]
    fn folder_matches_any_and_empty_is_unknown() {
        let c = |value: &str| condition(RuleField::Folder, RuleOperator::Equals, value);
        let m = MessageSummary { folder_ids: vec!["Label_1".into(), "INBOX".into()], ..message() };
        assert!(matches_message(c("inbox"), &m) && !matches_message(c("Trash"), &m));
        let m = MessageSummary { folder_ids: vec![], ..message() };
        assert!(!matches_message(c("Trash"), &m) && !matches_message(negated(c("Trash")), &m));
    }

    #[test]
    fn operator_field_mismatch_is_unknown_with_warning() {
        for (field, op) in [
            (RuleField::Subject, RuleOperator::GreaterThan),
            (RuleField::Subject, RuleOperator::IsTrue),
            (RuleField::SizeBytes, RuleOperator::Contains),
            (RuleField::SizeBytes, RuleOperator::Regex),
            (RuleField::IsRead, RuleOperator::Equals),
        ] {
            let (matched, warnings) = check_in(negated(condition(field, op, "1")), &context(&message()));
            assert!(!matched && warnings.iter().any(|w| w.kind == RuleWarningKind::OperatorNotSupported));
        }
    }

    // ----- Patterns -----

    #[test]
    fn case_sensitivity_is_honoured_by_every_text_operator() {
        use RuleOperator::*;
        for (op, value) in [
            (Equals, "Quarterly Report"),
            (Contains, "QUARTERLY"),
            (StartsWith, "quarterly"),
            (EndsWith, "REPORT"),
            (Wildcard, "QUARTERLY*"),
            (Regex, "^QUARTERLY"),
        ] {
            let c = condition(RuleField::Subject, op, value);
            assert!(matches(c.clone()), "{op:?}");
            assert!(!matches(RuleCondition { case_sensitive: true, ..c }), "{op:?}");
        }
    }

    #[test]
    fn czech_diacritics_match_case_insensitively_and_are_not_folded() {
        use RuleOperator::*;
        let m = with_subject("Žluťoučký kůň úpěl");
        for (op, value) in [
            (Equals, "ŽLUŤOUČKÝ KŮŇ ÚPĚL"),
            (Contains, "KŮŇ"),
            (StartsWith, "žLUŤOUČKÝ"),
            (Wildcard, "ŽLUŤ*ÚPĚL"),
            (Regex, "KŮŇ"),
        ] {
            let c = condition(RuleField::Subject, op, value);
            assert!(matches_message(c.clone(), &m), "{op:?}");
            assert!(!matches_message(RuleCondition { case_sensitive: true, ..c }, &m), "{op:?}");
        }
        assert!(!matches_message(subject_contains("kun"), &m));
    }

    #[test]
    fn decomposed_and_precomposed_diacritics_compare_equal() {
        let m = with_subject("Fakturac\u{30C}. 5");
        assert!(matches_message(subject_contains("faktura\u{10D}"), &m));
        assert!(matches_message(condition(RuleField::Subject, RuleOperator::Regex, "^FAKTURA\u{10C}"), &m));
    }

    #[test]
    fn ordinal_comparison_keeps_special_letters_distinct() {
        for (subject, value) in [("ı", "i"), ("ſ", "s"), ("ς", "σ"), ("straße", "STRASSE"), ("\u{1E9E}", "ß")] {
            assert_eq!(matches_message(subject_contains(value), &with_subject(subject)), subject == "ς", "{subject}");
        }
    }

    #[test]
    fn wildcard_is_literal_and_anchored() {
        for (pattern, subject, expected) in [
            ("price (1+1) [x].*", "price (1+1) [x].*", true),
            ("price (1+1) [x].*", "price (11) [x].*", false),
            ("a.b", "a.b", true),
            ("a.b", "axb", false),
            ("^$|\\{}", "^$|\\{}", true),
            ("100% *", "100% off", true),
            ("?x", "ax", true),
            ("?x", "x", false),
            ("**report**", "the report here", true),
            ("report", "the report", false),
            ("", "", true),
            ("*", "", true),
            ("a*a", "a", false),
            ("a*b?d*e", "a bcd bxd e", true),
            ("*ab*ba*", "aba", false),
            ("*ab*ba*", "abba", true),
            // `?` is one UTF-16 unit, as in the .NET application.
            ("?", "😀", false),
            ("??", "😀", true),
        ] {
            let c = condition(RuleField::Subject, RuleOperator::Wildcard, pattern);
            assert_eq!(matches_message(c, &with_subject(subject)), expected, "{pattern} on {subject}");
        }
        let m = message();
        let context = RuleEvaluationContext { plain_text_body: Some("first line\nsecond line"), ..context(&m) };
        assert!(check_in(condition(RuleField::Body, RuleOperator::Wildcard, "first*second line"), &context).0);
    }

    #[test]
    fn wildcard_with_many_stars_does_not_backtrack() {
        let pattern = "*a".repeat(400) + "*b";
        let m = with_subject(&"a".repeat(50_000));
        assert!(!matches_message(condition(RuleField::Subject, RuleOperator::Wildcard, &pattern), &m));
    }

    /// (ignore case, pattern, input, result of the .NET engine: 1 = match, 0 = no match, E = invalid pattern).
    #[rustfmt::skip]
    const DOTNET_RESULTS: &[(bool, &str, &str, char)] = &[
        (true, "abc$", "xABC\n", '1'),
        (true, "abc$", "xABC\n\n", '0'),
        (false, "abc\\Z", "abc\n", '1'),
        (false, "abc\\z", "abc\n", '0'),
        (false, "^b", "a\nb", '0'),
        (false, "(?m)^b$", "a\nb\nc", '1'),
        (false, "a$", "a\nb", '0'),
        (false, "(?m)a$", "a\nb", '1'),
        (false, "a.b", "a\nb", '0'),
        (false, "(?s)a.b", "a\nb", '1'),
        (false, "a(?s:.)b.", "a\nb\n", '0'),
        (false, "a(?i)b", "aB", '1'),
        (false, "(a(?i)b)c", "aBC", '0'),
        (false, "a(?-i)b", "aB", '0'),
        (true, "a(?-i)b", "AB", '0'),
        (true, "a(?-i)b", "Ab", '1'),
        (false, "(?i:a)b", "AB", '0'),
        (false, "(?i:a)b", "Ab", '1'),
        (false, "[a-z-[aeiou]]+x", "bcx", '1'),
        (false, "^[a-z-[aeiou]]+$", "bcd", '1'),
        (false, "^[a-z-[aeiou]]+$", "bad", '0'),
        (false, "^[^a-z-[0-9]]+$", "AB", '1'),
        (false, "^[^a-z-[0-9]]+$", "A5", '0'),
        (true, "^[a-z-[aeiou]]$", "E", '0'),
        (true, "^[a-z-[aeiou]]$", "F", '1'),
        (false, "[a-c-[b]", "b", 'E'),
        (false, "[[]", "[", '1'),
        (false, "[a[b]", "[", '1'),
        (false, "[a[b]c]", "bc]", '1'),
        (false, "[a&&b]", "&", '1'),
        (false, "[a&&b]", "b", '1'),
        (false, "[a~~b]", "~", '1'),
        (false, "[!--]", "+", '1'),
        (false, "[a-]", "-", '1'),
        (false, "[-a]", "-", '1'),
        (false, "[]a]", "]", '1'),
        (false, "[^]a]", "b", '1'),
        (false, "[]", "a", 'E'),
        (false, "[^]", "a", 'E'),
        (false, "[a-\\d]", "a", 'E'),
        (false, "[\\d-z]", "-", '1'),
        (false, "[\\d-z]", "y", '0'),
        (false, "[z-a]", "b", 'E'),
        (false, "[\\w.]+@x", "žl.uť@x", '1'),
        (false, "[\\b]", "b", '0'),
        (false, "[\\]]", "]", '1'),
        (false, "[\\-x]", "-", '1'),
        (false, "[^\\W\\d]+z", "5abz", '1'),
        (false, "^[\\S]+$", "a b", '0'),
        (false, "[\\s\\S]", "\n", '1'),
        (false, "a{2}", "caab", '1'),
        (false, "a{,3}", "a{,3}", '1'),
        (false, "a{,3}", "aaa", '0'),
        (false, "a{", "a{", '1'),
        (false, "a{x}", "a{x}", '1'),
        (false, "a{2,", "a{2,", '1'),
        (false, "{", "{", '1'),
        (false, "a{2,1}", "aa", 'E'),
        (false, "a**", "a", 'E'),
        (false, "a++", "aa", 'E'),
        (false, "a+?+", "aa", 'E'),
        (false, "a{2}{3}", "aaaaaa", 'E'),
        (false, "a???", "a", 'E'),
        (false, "*a", "a", 'E'),
        (false, "(*a)", "a", 'E'),
        (false, "a|+b", "a", 'E'),
        (false, "(?:a+)+?b", "aab", '1'),
        (false, "(a)\\1", "aa", '1'),
        (false, "(a)\\1", "ab", '0'),
        (true, "(a)\\1", "aA", '1'),
        (false, "(a)\\2", "aa", 'E'),
        (false, "(?<n>a)\\k<n>", "aa", '1'),
        (false, "(?'n'a)\\k'n'", "aa", '1'),
        (false, "(?<n>a)\\k'n'", "ab", '0'),
        (false, "(?<n>a)\\<n>", "aa", '1'),
        (false, "(?<n>a)(b)\\1", "abb", '1'),
        (false, "(?<n>a)(b)\\2", "aba", '1'),
        (false, "(?<n>a)(b)\\2", "abb", '0'),
        (false, "(?<n>x)(?<n>y)", "xy", '1'),
        (false, "\\k<n>", "a", 'E'),
        (false, "(?<1a>x)", "x", 'E'),
        (false, "(?<n-m>x)", "x", 'E'),
        (false, "(?<name", "x", 'E'),
        (false, "(?<3>x)y", "xy", '1'),
        (false, "\\1(a)", "aa", '0'),
        (false, "(?:\\1a|(a))+", "aa", '1'),
        (false, "\\10", "\\b", '0'),
        (false, "(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)\\10", "abcdefghijj", '1'),
        (false, "(a)\\11", "a\t", '1'),
        (false, "\\101", "A", '1'),
        (false, "\\08", "0", '0'),
        (false, "\\8", "8", 'E'),
        (false, "\\x41", "A", '1'),
        (false, "\\x4", "A", 'E'),
        (false, "\\u0041\\u010d", "Ač", '1'),
        (false, "\\u04", "a", 'E'),
        (false, "\\cA", "a", '0'),
        (false, "\\c", "a", 'E'),
        (false, "\\cJ", "\n", '1'),
        (false, "\\e", "e", '0'),
        (false, "\\a", "a", '0'),
        (false, "\\h", "h", 'E'),
        (false, "\\K", "K", 'E'),
        (false, "\\R", "\n", 'E'),
        (false, "\\X", "a", 'E'),
        (false, "\\Q", "Q", 'E'),
        (false, "\\_", "_", 'E'),
        (false, "\\-", "-", '1'),
        (false, "\\ ", "a b", '1'),
        (false, "\\ž", "ž", 'E'),
        (false, "\\p{L}+", "č", '1'),
        (false, "\\p{Lu}", "č", '0'),
        (true, "\\p{Lu}", "č", '1'),
        (true, "[\\p{Lu}x]", "č", '1'),
        (true, "[\\p{Lu}x]", "X", '1'),
        (true, "[^\\p{Lu}x]", "č", '0'),
        (true, "[^\\p{Lu}x]", "X", '0'),
        (false, "\\P{L}", "č", '0'),
        (false, "\\p{IsCyrillic}+", "Привет", '1'),
        (false, "\\p{IsCyrillic}", "abc", '0'),
        (false, "\\P{IsBasicLatin}", "abč", '1'),
        (false, "[\\p{IsGreek}]", "λ", '1'),
        (false, "\\p{IsNope}", "a", 'E'),
        (false, "\\p{Greek}", "λ", 'E'),
        (false, "\\p{l}", "a", 'E'),
        (false, "\\p{^L}", "a", 'E'),
        (false, "\\pL", "a", 'E'),
        (false, "\\p{L", "a", 'E'),
        (false, "(?x)a b # c", "ab", '1'),
        (false, "(?x) a \\  b", "a b", '1'),
        (false, "(?x)a [ b]", "a ", '1'),
        (false, "(?x)a +", "aaa", '1'),
        (false, "(?x: a b )c d", "abc d", '1'),
        (false, "a(?#comment)b", "ab", '1'),
        (false, "a(?#comment)+", "aa", '1'),
        (false, "a(?#comment", "a", 'E'),
        (false, "(?n)(a)(?<z>b)\\1", "abb", '1'),
        (false, "(?n)(a)\\1", "aa", 'E'),
        (false, "(?=a)a", "a", '1'),
        (false, "(?!a)a", "a", '0'),
        (false, "(?<=x)a", "xa", '1'),
        (false, "(?<!x)a", "xa", '0'),
        (false, "(?<=a+)b", "aab", '1'),
        (false, "(?<=^|,)b", "a,b", '1'),
        (false, "(?>a+)a", "aaa", '0'),
        (false, "(?i-x)A", "a", '1'),
        (false, "(?q)a", "a", 'E'),
        (false, "(?i", "a", 'E'),
        (false, "(?|a", "a", 'E'),
        (false, "(?P<n>a)", "a", 'E'),
        (false, "(?)a", "a", 'E'),
        (false, "()", "a", '1'),
        (false, "a|", "b", '1'),
        (false, "", "anything", '1'),
        (false, "a)", "a", 'E'),
        (false, "(a", "a", 'E'),
        (false, "\\bfoo\\b", "a foo.", '1'),
        (false, "\\bfoo\\b", "afoo", '0'),
        (false, "\\Bfoo", "afoo", '1'),
        (false, "\\w", "_", '1'),
        (false, "^\\w$", "‿", '1'),
        (false, "^\\w$", "\u{903}", '0'),
        (false, "^\\d$", "٣", '1'),
        (false, "^\\s$", "\u{A0}", '1'),
        (false, "^\\s$", "\u{85}", '1'),
        (false, "\\Aa", "ba", '0'),
        (false, "\\Ga", "ba", '0'),
        (false, "\\Ga", "ab", '1'),
        (true, "straße", "STRASSE", '0'),
        (true, "ŽLUŤ", "žluť", '1'),
        (true, "k", "K", '1'),
        (true, "i", "İ", '0'),
        (true, "i", "ı", '0'),
        (true, "[k]", "K", '1'),
        (true, "[a-z]", "K", '1'),
        (false, "^.$", "č", '1'),
        (false, "^[^a]$", "č", '1'),
        (false, "a{0}b", "b", '1'),
        (false, "(a*)*b", "aaab", '1'),
        (false, "(a|b)*c", "ababc", '1'),
        (false, "(?:)+a", "a", '1'),
        (false, "^*a", "a", '1'),
        (false, "$*a", "a", '1'),
        (false, "\\b*a", "a", '1'),
        (false, "(?=a)*a", "a", '1'),
        (false, "(?i)*a", "a", 'E'),
        (false, "a{1000}", "a", '0'),
        (false, "a{2147483648}", "a", 'E'),
        (false, "^a|b$", "xb", '1'),
        (false, "(a$|b$)", "xa", '1'),
        (false, "(a$)*b", "b", '1'),
        (false, "(?=.*foo$)bar", "bar foo", '1'),
        (false, "x$y", "x", '0'),
        (false, "x(?:$)", "x", '1'),
        (false, "https?://[^/\\s]+\\.(?:ru|cn)(?:/|$)", "see http://a.b.ru/x", '1'),
        (false, "(?:^|\\s)win(?:ner)?\\b", "you win!", '1'),
        (false, "\\$\\d+(?:[.,]\\d{2})?", "$5.00", '1'),
        (true, "^(re|fw|fwd):\\s*", "FWD: x", '1'),
        (false, "[Ѐ-ӿ]{3,}", "abПриветb", '1'),
        (false, "\\\\", "\\", '1'),
        (false, "^$", "", '1'),
        (false, "#", "#", '1'),
        (false, " ", "a b", '1'),
        (false, "&", "a&b", '1'),
        (false, "<b>", "<b>", '1'),
        (false, "]", "]", '1'),
        (false, "}", "}", '1'),
        (false, "-", "-", '1'),
        (false, "~", "~", '1'),
    ];

    #[test]
    fn regular_expressions_give_the_results_of_the_dotnet_engine() {
        let mut failures = vec![];
        for (ignore_case, pattern, input, expected) in DOTNET_RESULTS {
            let actual = match compile_regex(pattern, *ignore_case, 1_000_000) {
                Err(_) => 'E',
                Ok(regex) => match regex.is_match(*input) {
                    Ok(true) => '1',
                    Ok(false) => '0',
                    Err(_) => 'T',
                },
            };
            if actual != *expected {
                let translated = dotnet_regex::translate(pattern, *ignore_case);
                failures.push(format!("{pattern:?} on {input:?}: {actual} instead of {expected} ({translated:?})"));
            }
        }
        assert!(failures.is_empty(), "{failures:#?}");
    }

    #[test]
    fn unsupported_dotnet_constructs_are_refused_not_reinterpreted() {
        for (pattern, reason) in [
            ("(?<open>a)(?<-open>b)", "BalancingGroupNotSupported"),
            ("(a)?(?(1)b|c)", "ConditionalNotSupported"),
            (r"(?<2>a)\2", "NumberedGroupNotSupported"),
            (r"(?:(?<n>a)|(?<n>b))\k<n>", "ReferenceToRepeatedNameNotSupported"),
            (r"\p{IsRunic}", "UnknownUnicodeProperty"),
            (r"\uD800", "SurrogateNotSupported"),
        ] {
            let error = compile_regex(pattern, false, 1000).expect_err(pattern);
            assert_eq!(error.reason, reason, "{pattern}");
        }
        assert!(compile_regex(r"\uD83D\uDE00", false, 1000).unwrap().is_match("😀").unwrap());
        assert!(compile_regex(&("(".repeat(500) + &")".repeat(500)), false, 1000).is_err());
    }

    #[test]
    fn regex_exceeding_the_match_limit_is_unknown_with_warning() {
        let m = with_subject(EVIL_INPUT);
        let c = condition(RuleField::Subject, RuleOperator::Regex, EVIL);
        let result = evaluate_with(&RuleEvaluator::default(), vec![rule(c.clone()), rule(negated(c))], &context(&m));
        assert!(result.matches.is_empty());
        assert_eq!(count(&result, RuleWarningKind::RegexTimeout), 2);
        assert!(!result.warnings.iter().any(|w| w.message.contains("aaaa")));
    }

    /// The pattern that times out in the .NET application gets a definite answer from the linear engine.
    #[test]
    fn nested_quantifiers_without_references_run_in_linear_time() {
        let c = condition(RuleField::Subject, RuleOperator::Regex, "(a+)+$");
        let (matched, warnings) = check_in(c, &context(&with_subject(&("a".repeat(5000) + "!"))));
        assert!(!matched && warnings.is_empty());
    }

    #[test]
    fn regex_limit_on_one_recipient_does_not_hide_a_match_on_another() {
        let m = MessageSummary { to: vec![address(None, EVIL_INPUT), address(None, "aaab")], ..message() };
        let (matched, warnings) = check_in(condition(RuleField::Recipient, RuleOperator::Regex, EVIL), &context(&m));
        assert!(matched && warnings.iter().any(|w| w.kind == RuleWarningKind::RegexTimeout));
    }

    #[test]
    fn invalid_regex_is_unknown_and_warns_on_every_evaluation() {
        for pattern in ["([unclosed", "a{2,1}", "(?<name", "\\"] {
            let evaluator = RuleEvaluator::default();
            let r = rule(negated(condition(RuleField::Subject, RuleOperator::Regex, pattern)));
            for _ in 0..2 {
                let result = evaluate_with(&evaluator, vec![r.clone()], &context(&message()));
                assert!(result.matches.is_empty());
                assert_eq!(result.warnings.len(), 1);
                assert_eq!(result.warnings[0].kind, RuleWarningKind::InvalidPattern);
            }
        }
    }

    #[test]
    fn pattern_length_is_limited() {
        let evaluator =
            RuleEvaluator::with_options(RuleEvaluatorOptions { max_pattern_length: 10, ..Default::default() }).unwrap();
        for op in [RuleOperator::Regex, RuleOperator::Wildcard] {
            let r = rule(negated(condition(RuleField::Subject, op, "Quarterly*report")));
            let result = evaluate_with(&evaluator, vec![r], &context(&message()));
            assert!(result.matches.is_empty() && count(&result, RuleWarningKind::PatternTooLong) == 1);
        }
        let r = rule(condition(RuleField::Subject, RuleOperator::Wildcard, "Quarterly*"));
        let result = evaluate_with(&evaluator, vec![r], &context(&message()));
        assert!(result.matches.len() == 1 && result.warnings.is_empty());
    }

    #[test]
    fn same_pattern_with_different_case_options_is_cached_separately() {
        let evaluator = RuleEvaluator::default();
        let c = condition(RuleField::Subject, RuleOperator::Regex, "^quarterly");
        for (case_sensitive, expected) in [(false, 1), (true, 0), (false, 1)] {
            let r = rule(RuleCondition { case_sensitive, ..c.clone() });
            assert_eq!(evaluate_with(&evaluator, vec![r], &context(&message())).matches.len(), expected);
        }
    }

    #[test]
    fn options_are_validated() {
        let defaults = RuleEvaluatorOptions::default();
        assert_eq!((defaults.max_condition_depth, defaults.max_pattern_length), (8, 1000));
        for options in [
            RuleEvaluatorOptions { regex_backtrack_limit: 0, ..defaults.clone() },
            RuleEvaluatorOptions { regex_backtrack_limit: usize::MAX, ..defaults.clone() },
            RuleEvaluatorOptions { max_condition_depth: 0, ..defaults.clone() },
            RuleEvaluatorOptions { max_pattern_length: 0, ..defaults.clone() },
        ] {
            assert!(RuleEvaluator::with_options(options).is_err());
        }
    }

    // ----- Logic -----

    #[test]
    fn groups_combine_conditions_with_three_valued_logic() {
        use RuleGroupMode::{All, Any};
        let (t, f, u) = (always(), never(), unknown());
        // (mode, conditions, group matches, negated group matches)
        for (mode, conditions, plain, inverted) in [
            (All, vec![t.clone(), t.clone()], true, false),
            (All, vec![t.clone(), f.clone()], false, true),
            (Any, vec![f.clone(), t.clone()], true, false),
            (Any, vec![f.clone(), f.clone()], false, true),
            (All, vec![t.clone(), u.clone()], false, false),
            (All, vec![u.clone(), f.clone()], false, true),
            (Any, vec![u.clone(), t.clone()], true, false),
            (Any, vec![u.clone(), f.clone()], false, false),
            (All, vec![negated(u.clone())], false, false),
            (Any, vec![negated(u), f.clone()], false, false),
            (All, vec![negated(f.clone())], true, false),
            (All, vec![t], true, false),
            (Any, vec![f], false, true),
        ] {
            let g = group(mode, &conditions);
            assert_eq!(group_matches(g.clone()), plain, "{g:?}");
            assert_eq!(group_matches(negated_group(g.clone())), inverted, "negated {g:?}");
        }
    }

    #[test]
    fn nested_groups_are_evaluated() {
        // Subject contains Quarterly AND (sender is bob OR NOT(size > 4096))
        let big = group(RuleGroupMode::All, &[condition(RuleField::SizeBytes, RuleOperator::GreaterThan, "4096")]);
        let mut inner = group(RuleGroupMode::Any, &[condition(RuleField::SenderAddress, RuleOperator::StartsWith, "bob")]);
        inner.groups = vec![negated_group(big)];
        let mut r = rule(always());
        r.conditions.groups = vec![inner];
        assert_eq!(evaluate(vec![r.clone()]).matches.len(), 1);
        let m = MessageSummary { size_bytes: Some(10_000), ..message() };
        assert!(evaluate_with(&RuleEvaluator::default(), vec![r], &context(&m)).matches.is_empty());
    }

    #[test]
    fn rule_without_any_condition_never_matches() {
        let any = RuleConditionGroup { mode: RuleGroupMode::Any, ..Default::default() };
        let nested = RuleConditionGroup { groups: vec![Default::default(), any.clone()], ..Default::default() };
        let rules = [RuleConditionGroup::default(), nested, negated_group(any)]
            .map(|conditions| MailRule { conditions, ..rule(always()) });
        let result = evaluate(rules.into());
        assert!(result.matches.is_empty() && result.effective_actions.is_empty());
    }

    #[test]
    fn empty_nested_groups_use_vacuous_truth_when_the_rule_has_conditions() {
        for (mode, expected) in [(RuleGroupMode::All, true), (RuleGroupMode::Any, false)] {
            let mut g = group(RuleGroupMode::All, &[always()]);
            g.groups = vec![RuleConditionGroup { mode, ..Default::default() }];
            assert_eq!(group_matches(g), expected);
        }
    }

    #[test]
    fn depth_beyond_the_limit_is_unknown_with_warning() {
        let wrap = |g| RuleConditionGroup { groups: vec![g], ..Default::default() };
        let evaluator =
            RuleEvaluator::with_options(RuleEvaluatorOptions { max_condition_depth: 2, ..Default::default() }).unwrap();
        let depth2 = wrap(group(RuleGroupMode::All, &[always()]));
        let depth3 = RuleConditionGroup { mode: RuleGroupMode::Any, ..wrap(depth2.clone()) };
        let with = |conditions| MailRule { conditions, ..rule(always()) };
        let result = evaluate_with(&evaluator, vec![with(depth3.clone()), with(negated_group(depth3))], &context(&message()));
        assert!(result.matches.is_empty() && count(&result, RuleWarningKind::DepthExceeded) > 0);
        assert_eq!(evaluate_with(&evaluator, vec![with(depth2)], &context(&message())).matches.len(), 1);

        let mut deep = group(RuleGroupMode::All, &[always()]);
        for _ in 0..5_000 {
            deep = wrap(deep);
        }
        assert!(evaluate(vec![with(deep)]).matches.is_empty());
    }

    #[test]
    fn rules_run_by_order_then_id_and_disabled_or_foreign_rules_are_skipped() {
        let named = |name: &str, order, id| MailRule { id: Uuid::from_u128(id), name: name.into(), order, ..rule(always()) };
        let disabled = MailRule { is_enabled: false, ..named("disabled", 0, 1) };
        let here = MailRule { account_scope: vec![account()], ..named("here", 6, 1) };
        let elsewhere = MailRule { account_scope: vec![other_account()], ..named("elsewhere", 0, 1) };
        let result = evaluate(vec![
            named("tieB", 5, 11),
            here,
            named("second", 2, 10),
            disabled,
            named("tieA", 5, 10),
            elsewhere,
            named("first", 1, 11),
        ]);
        assert_eq!(names(&result), ["first", "second", "tieA", "tieB", "here"]);
    }

    #[test]
    fn stop_processing_stops_only_after_a_matching_active_rule() {
        let named = |name: &str, order, condition, stop_processing| MailRule {
            name: name.into(),
            order,
            stop_processing,
            actions: vec![highlight(name)],
            ..rule(condition)
        };
        let result = evaluate(vec![
            named("later", 2, always(), false),
            named("stopper", 1, always(), true),
            named("nonmatching", 0, never(), true),
        ]);
        assert_eq!(names(&result), ["stopper"]);
        assert_eq!(result.effective_actions, [highlight("stopper")]);

        let result = evaluate(vec![simulated(named("sim", 1, always(), true)), named("later", 2, always(), false)]);
        assert_eq!(names(&result), ["sim", "later"]);
        assert!(result.warnings.iter().any(|w| w.kind == RuleWarningKind::SimulatedStopProcessing && w.rule_name == "sim"));
    }

    #[test]
    fn no_rules_give_an_empty_result_and_repeated_calls_are_deterministic() {
        let result = evaluate(vec![]);
        assert!(result.matches.is_empty() && result.effective_actions.is_empty() && result.warnings.is_empty());
        assert!(!result.is_protected);

        let rules = vec![rule(always()), rule(unknown()), rule(never())];
        let evaluator = RuleEvaluator::default();
        let run = || {
            let result = evaluate_with(&evaluator, rules.clone(), &context(&message()));
            (result.matches.iter().map(|m| m.rule.id).collect::<Vec<_>>(), result.effective_actions)
        };
        assert_eq!(run(), run());
    }

    // ----- Actions -----

    #[test]
    fn simulation_rule_is_reported_but_contributes_no_effective_actions() {
        let result = evaluate(vec![simulated(acting(0, true, vec![highlight("#1"), trash()]))]);
        assert!(result.matches[0].is_simulation);
        assert_eq!(kinds(&result.matches[0].actions), [RuleActionKind::Highlight, RuleActionKind::MoveToTrash]);
        assert!(result.effective_actions.is_empty());
    }

    #[test]
    fn active_rules_contribute_effective_actions_in_rule_order() {
        let first = acting(1, false, vec![highlight("#1"), action(RuleActionKind::SuppressNotification, None)]);
        let second = acting(2, false, vec![action(RuleActionKind::AssignCategory, Some("news"))]);
        let result = evaluate(vec![second, first]);
        assert_eq!(
            kinds(&result.effective_actions),
            [RuleActionKind::Highlight, RuleActionKind::SuppressNotification, RuleActionKind::AssignCategory]
        );
        assert!(result.matches.iter().all(|m| !m.is_simulation));
    }

    #[test]
    fn destructive_action_needs_authorization_but_other_server_actions_do_not() {
        let r = acting(0, false, vec![highlight("#1"), trash()]);
        let result = evaluate(vec![r.clone()]);
        assert_eq!(kinds(&result.effective_actions), [RuleActionKind::Highlight]);
        assert_eq!(kinds(&result.matches[0].actions), [RuleActionKind::Highlight]);
        assert!(result.warnings.iter().any(|w| w.kind == RuleWarningKind::DestructiveActionNotAuthorized && w.rule_id == r.id));

        let result = evaluate(vec![acting(0, true, vec![trash()])]);
        assert_eq!(kinds(&result.effective_actions), [RuleActionKind::MoveToTrash]);
        assert!(result.warnings.is_empty());

        let harmless = vec![action(RuleActionKind::Flag, None), action(RuleActionKind::MarkRead, None)];
        assert_eq!(evaluate(vec![acting(0, false, harmless)]).effective_actions.len(), 2);
    }

    #[test]
    fn protect_covers_the_same_and_later_rules_but_not_earlier_ones() {
        use RuleActionKind::{Highlight, MoveToTrash, Protect};
        let result = evaluate(vec![acting(2, true, vec![trash(), highlight("#1")]), acting(1, false, vec![protect()])]);
        assert!(result.is_protected);
        assert_eq!(kinds(&result.effective_actions), [Protect, Highlight]);
        assert_eq!(count(&result, RuleWarningKind::DestructiveActionProtected), 1);

        let result = evaluate(vec![acting(1, true, vec![trash(), protect()])]);
        assert!(result.is_protected);
        assert_eq!(kinds(&result.effective_actions), [Protect]);

        let result = evaluate(vec![acting(2, false, vec![protect()]), acting(1, true, vec![trash()])]);
        assert!(result.is_protected);
        assert_eq!(kinds(&result.effective_actions), [MoveToTrash, Protect]);
    }

    #[test]
    fn protect_of_a_simulated_or_non_matching_rule_does_not_protect() {
        let non_matching = MailRule { order: 1, actions: vec![protect()], ..rule(never()) };
        for protecting in [simulated(acting(1, false, vec![protect()])), non_matching] {
            let result = evaluate(vec![protecting, acting(2, true, vec![trash()])]);
            assert!(!result.is_protected);
            assert_eq!(kinds(&result.effective_actions), [RuleActionKind::MoveToTrash]);
        }
    }

    #[test]
    fn simulated_match_shows_protected_destructive_actions_as_blocked() {
        let result = evaluate(vec![acting(1, false, vec![protect()]), simulated(acting(2, true, vec![trash()]))]);
        assert!(result.matches[1].is_simulation && result.matches[1].actions.is_empty());
        assert_eq!(count(&result, RuleWarningKind::DestructiveActionProtected), 1);
    }

    #[test]
    fn mark_for_deletion_is_local_and_dropped_for_a_protected_message() {
        let mark = RuleActionKind::MarkForDeletion;
        assert!(!mark.is_destructive() && !mark.changes_server_state() && mark.is_executed_per_message());
        let result = evaluate(vec![acting(0, false, vec![action(mark, None)])]);
        assert_eq!(kinds(&result.effective_actions), [mark]);
        assert!(result.warnings.is_empty());

        let marking = acting(2, false, vec![action(mark, None), highlight("#1")]);
        let result = evaluate(vec![marking.clone(), acting(1, false, vec![protect()])]);
        assert_eq!(kinds(&result.effective_actions), [RuleActionKind::Protect, RuleActionKind::Highlight]);
        assert!(result.warnings.iter().any(|w| w.kind == RuleWarningKind::DestructiveActionProtected && w.rule_id == marking.id));
    }

    #[test]
    fn only_the_first_active_destructive_action_is_effective() {
        let first = acting(1, true, vec![move_to(Some("Archive")), trash()]);
        let second = acting(2, true, vec![action(RuleActionKind::ReportSpam, None)]);
        let result = evaluate(vec![first, second]);
        assert_eq!(kinds(&result.effective_actions), [RuleActionKind::MoveToFolder]);
        assert_eq!(count(&result, RuleWarningKind::ConflictingDestructiveAction), 2);

        let result = evaluate(vec![simulated(acting(1, true, vec![trash()])), acting(2, true, vec![move_to(Some("Archive"))])]);
        assert_eq!(kinds(&result.effective_actions), [RuleActionKind::MoveToFolder]);

        let stop = MailRule { stop_processing: true, ..acting(1, false, vec![highlight("#1")]) };
        let result = evaluate(vec![stop, acting(2, true, vec![trash()])]);
        assert!(!result.effective_actions.iter().any(|a| a.kind.is_destructive()));
    }

    #[test]
    fn move_to_folder_without_target_is_dropped_with_warning() {
        for folder in [None, Some(""), Some("   ")] {
            let result = evaluate(vec![acting(0, true, vec![move_to(folder)])]);
            assert!(result.effective_actions.is_empty() && count(&result, RuleWarningKind::InvalidAction) == 1);
        }
    }

    #[test]
    fn warnings_do_not_contain_message_content() {
        let m = with_subject(&format!("{EVIL_INPUT} SECRET-SUBJECT Quarterly"));
        let context = RuleEvaluationContext { plain_text_body: Some("SECRET-BODY"), ..context(&m) };
        let regex = |pattern| rule(condition(RuleField::Subject, RuleOperator::Regex, pattern));
        let rules = vec![regex(EVIL), regex("(["), acting(0, false, vec![trash()])];
        let result = evaluate_with(&RuleEvaluator::default(), rules, &context);
        assert_eq!(result.warnings.len(), 3);
        assert!(!result.warnings.iter().any(|w| w.message.contains("SECRET")));
    }

    // ----- Requirements -----

    #[test]
    fn needs_body_finds_nested_body_conditions() {
        let mut nested = rule(always());
        assert!(!needs_body(&nested));
        nested.conditions.groups = vec![group(RuleGroupMode::All, &[condition(RuleField::Body, RuleOperator::Contains, "x")])];
        assert!(needs_body(&nested));
    }

    #[test]
    fn applicable_rules_filters_disabled_scoped_and_unassigned_in_order() {
        let mut settings = AccountSettings::new(account(), "A", MailProtocol::Mock);
        let named = |name: &str, order| MailRule { name: name.into(), order, ..rule(always()) };
        let late = named("late", 5);
        let rules = [
            late.clone(),
            named("early", 1),
            MailRule { is_enabled: false, ..named("disabled", 0) },
            MailRule { account_scope: vec![other_account()], ..named("foreign", 0) },
            MailRule { account_scope: vec![account()], ..named("scoped", 3) },
        ];
        let applicable =
            |settings: &AccountSettings| applicable_rules(&rules, settings).iter().map(|r| r.name.clone()).collect::<Vec<_>>();
        assert_eq!(applicable(&settings), ["early", "scoped", "late"]);
        settings.rule_ids = vec![late.id];
        assert_eq!(applicable(&settings), ["late"]);
    }
}
