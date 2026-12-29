//! Maps PopMan rules and sender lists to rule drafts, always in simulation mode without authorization. Approximations are
//! reported; a condition without an equivalent makes the whole rule unsupported.
use super::{
    super::{
        limits, sha256_hex,
        text::{clean, clean_name, fold, truncate},
    },
    rules_parser::*,
};
use mailmonitor_core::{
    account_setup::email,
    accounts::AccountId,
    import::*,
    rules::{
        MailRule, RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleField, RuleGroupMode, RuleOperator,
        validator,
    },
};
use std::collections::{HashMap, HashSet};
use uuid::Uuid;

/// PopMan's word boundaries besides the ends of the text, as a regex character class.
const WORD_BOUNDARY_CLASS: &str = r#"[\s.?!,:;@<>'$&|´`"()\[\]{}+\-*\\/~%=]"#;
const MAX_REFERENCE_DEPTH: usize = 8;
const MAX_CATEGORY_LENGTH: usize = 100;

/// Account names of the source, ignoring case; the first of equal names wins.
#[derive(Default)]
pub struct AccountNames(HashMap<String, AccountId>);
impl AccountNames {
    pub fn add(&mut self, name: &str, id: AccountId) {
        self.0.entry(fold(name)).or_insert(id);
    }
    fn find(&self, name: &str) -> Option<AccountId> {
        self.0.get(&fold(name.trim())).copied()
    }
}

#[derive(Default)]
pub struct MappedRules {
    pub rules: Vec<ImportedRuleDraft>,
    pub unsupported: Vec<ImportUnsupportedItem>,
    pub notices: Vec<ImportNotice>,
}

/// Why a rule cannot be imported.
enum Refusal {
    UndefinedReference(String),
    Unsupported(ImportNotice),
}
type Mapped<T> = Result<T, Refusal>;

fn refuse<T>(notice: ImportNotice) -> Mapped<T> {
    Err(Refusal::Unsupported(notice))
}

pub fn map_rules(document: &Document, accounts: &AccountNames) -> MappedRules {
    use ImportNoticeCode::*;
    let mut result = MappedRules::default();
    let unsupported =
        |name: &str, reason| ImportUnsupportedItem { category: ImportItemCategory::Rule, name: name.to_owned(), reason };
    let mut definitions = HashMap::new();
    for definition in &document.definitions {
        definitions.entry(fold(&definition.name)).or_insert(&definition.values[..]);
    }
    let mut pop_man_would_reject = !document.errors.is_empty();
    for error in &document.errors {
        let notice = match &error.kind {
            RuleErrorKind::TooLarge => ImportNotice::error(RuleTooLarge),
            RuleErrorKind::Syntax(reason) => ImportNotice::error(RuleSyntaxError).arg(reason),
        };
        result.unsupported.push(unsupported("", notice.at(error.line)));
    }
    if document.truncated_at_limit {
        result.notices.push(ImportNotice::warning(SourceLimitExceeded).arg("rules"));
    }
    for (index, rule) in (1..).zip(&document.rules) {
        let name = rule.name.as_deref().and_then(clean_name).unwrap_or_else(|| format!("Rule #{index}"));
        let mut mapper = RuleMapper { definitions: &definitions, notices: vec![], line: rule.line };
        match mapper.map(rule, &name, index, accounts) {
            Ok(draft) => result.rules.push(draft),
            Err(Refusal::Unsupported(notice)) => result.unsupported.push(unsupported(&name, notice)),
            Err(Refusal::UndefinedReference(reference)) => {
                pop_man_would_reject = true;
                let notice = ImportNotice::error(RuleUndefinedReference).arg(truncate(&reference, 40));
                result.unsupported.push(unsupported(&name, notice.at(rule.line)));
            }
        }
    }
    if pop_man_would_reject {
        result.notices.push(ImportNotice::warning(RuleFileWouldBeRejectedByPopMan));
    }
    result
}

/// A validated entry of a sender list, in lower case.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub enum ListEntry {
    Address(String),
    /// Includes its subdomains.
    Domain(String),
}
impl ListEntry {
    fn text(&self) -> &str {
        match self {
            Self::Address(text) | Self::Domain(text) => text,
        }
    }
    fn parse(line: &str) -> Option<Self> {
        if line.chars().any(|c| c.is_whitespace() || c.is_control() || matches!(c, '*' | '?')) {
            return None;
        }
        match line.strip_prefix('@') {
            None if line.contains('@') => {
                let address = email::normalize(line)?;
                Some(Self::Address(format!("{}@{}", address.local_part.to_lowercase(), address.domain)))
            }
            domain => email::normalize_host_name(domain.unwrap_or(line)).map(Self::Domain),
        }
    }
}

/// One entry per line; invalid entries are reported and skipped.
pub fn parse_sender_list(
    text: &str,
    list_name: &str,
    unsupported: &mut Vec<ImportUnsupportedItem>,
    notices: &mut Vec<ImportNotice>,
) -> Vec<ListEntry> {
    let mut entries = vec![];
    let mut seen = HashSet::new();
    for (number, line) in (1..).zip(text.split('\n')).map(|(n, l)| (n, l.trim())).filter(|(_, l)| !l.is_empty()) {
        if entries.len() >= limits::MAX_LIST_ENTRIES {
            notices.push(ImportNotice::warning(ImportNoticeCode::SourceLimitExceeded).arg(list_name));
            break;
        }
        match ListEntry::parse(line) {
            Some(entry) if seen.insert(entry.clone()) => entries.push(entry),
            Some(_) => {}
            None => unsupported.push(ImportUnsupportedItem {
                category: ImportItemCategory::ListEntry,
                name: list_name.into(),
                reason: ImportNotice::warning(ImportNoticeCode::RuleListEntryInvalid).arg(list_name).at(number),
            }),
        }
    }
    entries
}

/// "Mark for deletion" when PopMan only marked black-listed mail, otherwise "Move to Trash".
pub fn map_black_list(entries: &[ListEntry], pop_man_marked_only: bool) -> Option<ImportedRuleDraft> {
    let (action, notice) = if pop_man_marked_only {
        (RuleActionKind::MarkForDeletion, ImportNotice::info(ImportNoticeCode::RuleSimulationMode))
    } else {
        (RuleActionKind::MoveToTrash, ImportNotice::warning(ImportNoticeCode::RuleBlackListWasDelete))
    };
    map_sender_list(entries, "blacklist", "PopMan black list", action, vec![notice])
}

/// Exempts the senders from destructive actions of later rules.
pub fn map_white_list(entries: &[ListEntry]) -> Option<ImportedRuleDraft> {
    let notices = vec![
        ImportNotice::warning(ImportNoticeCode::RuleWhiteListPartial),
        ImportNotice::info(ImportNoticeCode::RuleSimulationMode),
    ];
    map_sender_list(entries, "whitelist", "PopMan white list", RuleActionKind::Protect, notices)
}

fn map_sender_list(
    entries: &[ListEntry],
    item_id: &str,
    name: &str,
    action: RuleActionKind,
    notices: Vec<ImportNotice>,
) -> Option<ImportedRuleDraft> {
    if entries.is_empty() {
        return None;
    }
    let mut conditions = vec![];
    for entry in entries {
        match entry {
            ListEntry::Address(address) => {
                conditions.push(condition(RuleField::SenderAddress, None, RuleOperator::Equals, address));
            }
            ListEntry::Domain(domain) => conditions.extend([
                condition(RuleField::SenderDomain, None, RuleOperator::Equals, domain),
                condition(RuleField::SenderDomain, None, RuleOperator::EndsWith, format!(".{domain}")),
            ]),
        }
    }
    let text = entries.iter().map(ListEntry::text).collect::<Vec<_>>().join("\n");
    Some(ImportedRuleDraft {
        item_id: item_id.into(),
        rule: MailRule {
            conditions: RuleConditionGroup { mode: RuleGroupMode::Any, conditions, ..Default::default() },
            actions: vec![RuleAction { kind: action, argument: None }],
            ..MailRule::new(Uuid::new_v4(), name)
        },
        original_text: Some(truncate(&text, limits::MAX_ORIGINAL_TEXT_CHARS).to_owned()),
        line: None,
        content_hash: Some(hash(&format!("popman-{item_id}"), &text)),
        status: ImportItemStatus::NeedsReview,
        duplicate_of: None,
        notices,
    })
}

/// Stored in the import ledger; must stay the same as in the .NET application.
fn hash(kind: &str, content: &str) -> String {
    sha256_hex(format!("{kind}\n{content}").as_bytes())
}

fn condition(field: RuleField, header: Option<&str>, operator: RuleOperator, value: impl Into<String>) -> RuleCondition {
    RuleCondition {
        field,
        operator,
        value: value.into(),
        header_name: header.map(str::to_owned),
        case_sensitive: false,
        negate: false,
    }
}

/// A condition or a group; groups are flattened where possible to keep the tree shallow.
enum Node {
    Condition(RuleCondition),
    Group(RuleConditionGroup),
}
impl Node {
    fn combine(mode: RuleGroupMode, children: Vec<Self>) -> Self {
        let mut result = RuleConditionGroup { mode, ..Default::default() };
        for child in children {
            match child {
                Self::Condition(condition) => result.conditions.push(condition),
                Self::Group(group) if !group.negate && group.mode == mode => {
                    result.conditions.extend(group.conditions);
                    result.groups.extend(group.groups);
                }
                Self::Group(group) => result.groups.push(group),
            }
        }
        Self::Group(result)
    }
    /// A single child stays as it is.
    fn join(mode: RuleGroupMode, mut children: Vec<Self>) -> Self {
        if children.len() == 1 { children.remove(0) } else { Self::combine(mode, children) }
    }
    fn negated(self) -> Self {
        match self {
            Self::Condition(c) => Self::Condition(RuleCondition { negate: !c.negate, ..c }),
            Self::Group(g) => Self::Group(RuleConditionGroup { negate: !g.negate, ..g }),
        }
    }
    fn into_group(self) -> RuleConditionGroup {
        match self {
            Self::Condition(condition) => RuleConditionGroup { conditions: vec![condition], ..Default::default() },
            Self::Group(group) => group,
        }
    }
}

struct RuleMapper<'a> {
    definitions: &'a HashMap<String, &'a [PopManString]>,
    notices: Vec<ImportNotice>,
    line: usize,
}

impl RuleMapper<'_> {
    fn info(&mut self, code: ImportNoticeCode, line: usize) {
        self.notices.push(ImportNotice::info(code).at(line));
    }
    fn warn(&mut self, code: ImportNoticeCode, line: usize) {
        self.notices.push(ImportNotice::warning(code).at(line));
    }

    fn map(&mut self, rule: &Rule, name: &str, index: i32, accounts: &AccountNames) -> Mapped<ImportedRuleDraft> {
        use ImportNoticeCode::*;
        let mut groups = vec![];
        for group in &rule.cnf {
            let children = group.iter().map(|c| self.condition(c)).collect::<Mapped<Vec<_>>>()?;
            groups.push(Node::join(RuleGroupMode::Any, children));
        }
        let conditions = Node::join(RuleGroupMode::All, groups).into_group();

        let mut enabled = true;
        let mut actions = vec![];
        for call in &rule.actions {
            enabled &= self.action(call, &mut actions)?;
        }
        // "MarkForDelete, Delete": the message is deleted anyway.
        if actions.iter().any(|a| a.kind == RuleActionKind::MoveToTrash) {
            actions.retain(|a| a.kind != RuleActionKind::MarkForDeletion);
        }
        if actions.is_empty() {
            return refuse(ImportNotice::error(RuleNoSupportedActions).at(rule.line));
        }

        let mut account_scope = vec![];
        for account in self.resolve(rule.accounts.as_deref().unwrap_or_default(), 0)? {
            match accounts.find(&account.text) {
                Some(id) => account_scope.push(id),
                None => {
                    let notice = ImportNotice::warning(RuleAccountUnmatched).maybe_arg(clean_name(&account.text));
                    self.notices.push(notice.at(rule.line));
                    enabled = false;
                }
            }
        }
        if actions.iter().any(|a| a.kind.is_destructive()) {
            self.notices.push(ImportNotice::info(RuleSimulationMode));
        }
        if !enabled {
            self.warn(RuleDisabledUnsupported, rule.line);
        }
        let mut notices = std::mem::take(&mut self.notices);
        let needs_review = !enabled || notices.iter().any(|n| n.severity >= ImportNoticeSeverity::Warning);
        let mut seen = HashSet::new();
        notices.retain(|n| seen.insert(n.clone()));
        let normalized = rule.text.split_whitespace().collect::<Vec<_>>().join(" ");
        Ok(ImportedRuleDraft {
            item_id: format!("rule@{}", rule.line),
            // New rules are in simulation mode without authorization.
            rule: MailRule {
                is_enabled: enabled,
                order: index,
                account_scope,
                conditions,
                actions,
                ..MailRule::new(Uuid::new_v4(), name)
            },
            original_text: Some(rule.text.clone()),
            line: Some(rule.line),
            content_hash: Some(hash("popman-rule", &normalized)),
            status: if needs_review { ImportItemStatus::NeedsReview } else { ImportItemStatus::Ready },
            duplicate_of: None,
            notices,
        })
    }

    /// False when the rule must be imported disabled.
    fn action(&mut self, call: &ActionCall, actions: &mut Vec<RuleAction>) -> Mapped<bool> {
        use ImportNoticeCode::*;
        let mut add_once = |kind| {
            if !actions.iter().any(|a: &RuleAction| a.kind == kind) {
                actions.push(RuleAction { kind, argument: None });
            }
        };
        let parameter = match &call.parameters[..] {
            [single] => Some(single.as_str()),
            _ => None,
        };
        match call.name.to_ascii_uppercase().as_str() {
            // PopMan only marked the message.
            "MARKFORDELETE" => add_once(RuleActionKind::MarkForDeletion),
            "DELETE" => {
                add_once(RuleActionKind::MoveToTrash);
                self.warn(RuleDeleteWasImmediate, call.line);
            }
            "NOTNEW" => add_once(RuleActionKind::SuppressNotification),
            "READ" => {
                add_once(RuleActionKind::MarkRead);
                self.warn(RuleMarkReadChangesServer, call.line);
            }
            "PROTECT" => add_once(RuleActionKind::Protect),
            // The path of the sound file is not used.
            "PLAYSOUND" | "PLAYSINGLESOUND" => {
                add_once(RuleActionKind::PlaySound);
                self.info(RuleSoundFileNotImported, call.line);
            }
            "COLOR" => {
                let Some(color) = parameter.and_then(parse_color) else {
                    self.warn(RuleColorInvalid, call.line);
                    return Ok(false);
                };
                actions.push(RuleAction { kind: RuleActionKind::Highlight, argument: Some(color) });
            }
            "PREPENDSUBJECT" => {
                let Some(category) = parameter.and_then(|p| clean(p, MAX_CATEGORY_LENGTH)) else {
                    self.notices.push(ImportNotice::warning(RuleActionUnsupported).arg(&call.name).at(call.line));
                    return Ok(false);
                };
                actions.push(RuleAction { kind: RuleActionKind::AssignCategory, argument: Some(category) });
                self.info(RulePrependSubjectAsCategory, call.line);
            }
            // Programs are never started and nothing is printed automatically.
            "OPEN" | "PRINT" => {
                self.notices.push(ImportNotice::warning(RuleActionUnsupported).arg(&call.name).at(call.line));
                return Ok(false);
            }
            // PopMan rejects the whole rules file.
            _ => return refuse(ImportNotice::error(RuleSyntaxError).arg("unknown action").at(call.line)),
        }
        Ok(true)
    }

    fn condition(&mut self, source: &Condition) -> Mapped<Node> {
        use ImportNoticeCode::*;
        let values = self.resolve(&source.values, 0)?;
        if source.predicate != Predicate::IsEmpty && values.is_empty() {
            return refuse(ImportNotice::error(RuleSyntaxError).arg("empty list").at(source.line));
        }
        // Real concatenation of areas has no equivalent.
        if source.join == AreaJoin::Plus && source.quantor == Quantor::All {
            return refuse(ImportNotice::error(RuleConcatenationUnsupported).at(source.line));
        }
        let areas = source.areas.iter().map(|a| self.area(a, source, &values)).collect::<Mapped<Vec<_>>>()?;
        let mode = match source.join {
            AreaJoin::And => RuleGroupMode::All,
            // For "+", "contains none of" and "is empty" must hold for every area.
            AreaJoin::Plus if source.predicate == Predicate::IsEmpty || source.quantor == Quantor::None => RuleGroupMode::All,
            _ => RuleGroupMode::Any,
        };
        if source.join == AreaJoin::Plus && source.quantor == Quantor::Single && source.predicate == Predicate::Contains {
            self.notices.push(ImportNotice::info(RuleAreaApproximated).arg("+").at(source.line));
        }
        let node = Node::join(mode, areas);
        Ok(if source.not { node.negated() } else { node })
    }

    fn area(&mut self, area: &Area, source: &Condition, values: &[PopManString]) -> Mapped<Node> {
        use ImportNoticeCode::*;
        let line = source.line;
        let short = truncate(&area.name, 40);
        let unsupported = |name: String| refuse(ImportNotice::error(RuleAreaUnsupported).arg(name).at(line));
        if area.raw {
            return unsupported(format!("<{short}>"));
        }
        let mut header = None;
        let fields: &[RuleField] = match area.name.to_ascii_lowercase().as_str() {
            // The raw header, source and HTML have no equivalent.
            "header" | "mail" | "html" => return unsupported(short.into()),
            "subject" => &[RuleField::Subject],
            // PopMan matched the whole decoded value; here the address and the display name are separate.
            "from" => {
                self.notices.push(ImportNotice::info(RuleAreaApproximated).arg("From").at(line));
                &[RuleField::SenderAddress, RuleField::SenderDisplayName]
            }
            "to" | "cc" => {
                self.notices.push(ImportNotice::info(RuleAreaApproximated).arg(short).at(line));
                &[RuleField::Recipient]
            }
            "message" => {
                self.info(RuleRequiresBody, line);
                &[RuleField::Body]
            }
            _ if is_header_name(&area.name) => {
                header = Some(area.name.as_str());
                &[RuleField::Header]
            }
            _ => return unsupported(short.into()),
        };
        let nodes = fields.iter().map(|f| self.values(*f, header, source, values)).collect::<Mapped<Vec<_>>>()?;
        // A negative quantor must hold for both parts of From.
        let mode = if source.quantor == Quantor::None { RuleGroupMode::All } else { RuleGroupMode::Any };
        Ok(Node::join(mode, nodes))
    }

    fn values(&mut self, field: RuleField, header: Option<&str>, source: &Condition, values: &[PopManString]) -> Mapped<Node> {
        if source.predicate == Predicate::IsEmpty {
            return Ok(Node::Condition(condition(field, header, RuleOperator::Equals, "")));
        }
        let mut nodes = vec![];
        for value in values {
            nodes.push(Node::Condition(self.value(field, header, source.predicate, value, source.line)?));
        }
        Ok(match source.quantor {
            Quantor::Single => nodes.remove(0),
            Quantor::Any => Node::join(RuleGroupMode::Any, nodes),
            Quantor::All => Node::join(RuleGroupMode::All, nodes),
            Quantor::None => Node::combine(RuleGroupMode::Any, nodes).negated(),
        })
    }

    fn value(
        &mut self,
        field: RuleField,
        header: Option<&str>,
        predicate: Predicate,
        value: &PopManString,
        line: usize,
    ) -> Mapped<RuleCondition> {
        use ImportNoticeCode::*;
        let text = &value.text;
        match value.kind {
            StringKind::Substring => {
                let operator = match predicate {
                    Predicate::Equals => RuleOperator::Equals,
                    Predicate::BeginsWith => RuleOperator::StartsWith,
                    Predicate::EndsWith => RuleOperator::EndsWith,
                    Predicate::Contains | Predicate::IsEmpty => RuleOperator::Contains,
                };
                Ok(condition(field, header, operator, text))
            }
            StringKind::Word if predicate == Predicate::Equals => Ok(condition(field, header, RuleOperator::Equals, text)),
            StringKind::Word => {
                self.info(RuleWordMatchApproximated, line);
                let before = format!(r"(?<=\A|{WORD_BOUNDARY_CLASS})");
                let after = format!(r"(?=\z|{WORD_BOUNDARY_CLASS})");
                let word = escape_regex(text);
                let pattern = match predicate {
                    Predicate::BeginsWith => format!(r"\A{word}{after}"),
                    Predicate::EndsWith => format!(r"{before}{word}\z"),
                    _ => format!("{before}{word}{after}"),
                };
                Ok(condition(field, header, RuleOperator::Regex, pattern))
            }
            StringKind::Regex => {
                let pattern = match predicate {
                    Predicate::Equals => format!(r"\A(?:{text})\z"),
                    Predicate::BeginsWith => format!(r"\A(?:{text})"),
                    Predicate::EndsWith => format!(r"(?:{text})\z"),
                    _ => text.clone(),
                };
                let mut result = condition(field, header, RuleOperator::Regex, pattern);
                result.case_sensitive = true;
                if !is_valid_regex(&result) {
                    return refuse(ImportNotice::error(RuleRegexInvalid).at(line));
                }
                self.warn(RuleRegexVerify, line);
                Ok(result)
            }
            StringKind::Reference => Err(Refusal::UndefinedReference(text.clone())),
        }
    }

    /// Expands named strings and lists, which may be defined anywhere in the file.
    fn resolve(&self, values: &[PopManString], depth: usize) -> Mapped<Vec<PopManString>> {
        if depth > MAX_REFERENCE_DEPTH {
            return refuse(ImportNotice::error(ImportNoticeCode::RuleUndefinedReference).at(self.line));
        }
        let mut result = vec![];
        for value in values {
            if value.kind != StringKind::Reference {
                result.push(value.clone());
                continue;
            }
            let Some(definition) = self.definitions.get(&fold(&value.text)) else {
                return Err(Refusal::UndefinedReference(value.text.clone()));
            };
            result.extend(self.resolve(definition, depth + 1)?);
            if result.len() > limits::MAX_DEFINITION_VALUES {
                return refuse(ImportNotice::error(ImportNoticeCode::RuleTooLarge).at(self.line));
            }
        }
        Ok(result)
    }
}

/// Accepted by the rule evaluator, within its pattern limits.
fn is_valid_regex(condition: &RuleCondition) -> bool {
    let probe = MailRule {
        conditions: RuleConditionGroup { conditions: vec![condition.clone()], ..Default::default() },
        actions: vec![RuleAction { kind: RuleActionKind::SuppressNotification, argument: None }],
        ..MailRule::new(Uuid::nil(), "probe")
    };
    !validator::validate_detailed(&probe, &Default::default()).iter().any(|p| p.is_error)
}

/// Escapes the same characters as `Regex.Escape` of .NET, so both applications produce equal rules.
fn escape_regex(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '\t' => result.push_str(r"\t"),
            '\n' => result.push_str(r"\n"),
            '\r' => result.push_str(r"\r"),
            '\x0c' => result.push_str(r"\f"),
            '\\' | '*' | '+' | '?' | '|' | '{' | '[' | '(' | ')' | '^' | '$' | '.' | '#' | ' ' => result.extend(['\\', c]),
            _ => result.push(c),
        }
    }
    result
}

/// Six hex digits after an optional `#`, as `#RRGGBB`.
fn parse_color(value: &str) -> Option<String> {
    let text = value.trim();
    let digits = text.strip_prefix('#').unwrap_or(text);
    let is_valid = digits.len() == 6 && digits.bytes().all(|b| b.is_ascii_hexdigit());
    is_valid.then(|| format!("#{}", digits.to_ascii_uppercase()))
}

/// Printable ASCII except ':' and space (RFC 5322).
fn is_header_name(name: &str) -> bool {
    name.len() <= 76 && name.bytes().all(|b| b.is_ascii_graphic() && b != b':')
}
