//! Editor of one rule: conditions with one level of groups, actions, validation, unsaved changes and the authorization of
//! actions that move mail.

use crate::{
    rules_text as text,
    strings::{tr, trf},
    ui::{self, ConditionItem, RuleAccount, RuleDetail, RuleFields, RuleItem},
};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, palette},
    agents::{self, AgentSettings, HandoffBlock, RuleHandoff},
    configuration::sounds,
    messages::{FolderKind, MailFolder},
    rules::{
        MailRule, RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleExecutionMode, RuleField, RuleGroupMode,
        RuleOperator, RuleReach, evaluator::RuleEvaluatorOptions, validator::validate_detailed,
    },
};
use mailmonitor_security::text::clean_single_line;
use slint::{ModelRc, SharedString};
use std::{cell::RefCell, rc::Rc};
use uuid::Uuid;

/// More conditions (an imported sender list) are kept unchanged instead of being shown as rows.
const MAX_ROWS: usize = 300;
/// Time that the .NET application gives one match; the evaluator bounds the steps to about the same effort.
const REGEX_LIMIT_MS: &str = "100";

const FIELDS: [RuleField; 13] = [
    RuleField::SenderAddress,
    RuleField::SenderDisplayName,
    RuleField::SenderDomain,
    RuleField::Subject,
    RuleField::Recipient,
    RuleField::Header,
    RuleField::Body,
    RuleField::SizeBytes,
    RuleField::AgeMinutes,
    RuleField::HasAttachments,
    RuleField::IsRead,
    RuleField::Account,
    RuleField::Folder,
];

pub fn field_names() -> Vec<&'static str> {
    FIELDS.map(text::field).into()
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum FieldType {
    Text,
    Number,
    Boolean,
}

fn type_of(field: RuleField) -> FieldType {
    match field {
        RuleField::SizeBytes | RuleField::AgeMinutes => FieldType::Number,
        RuleField::HasAttachments | RuleField::IsRead => FieldType::Boolean,
        _ => FieldType::Text,
    }
}

/// An operator and whether it is negated.
type Operator = (RuleOperator, bool);

fn operators_for(kind: FieldType) -> Vec<Operator> {
    use RuleOperator::*;
    match kind {
        FieldType::Number => {
            vec![
                (GreaterThan, false),
                (LessThan, false),
                (GreaterOrEqual, false),
                (LessOrEqual, false),
                (Equals, false),
                (Equals, true),
            ]
        }
        FieldType::Boolean => vec![(IsTrue, false), (IsFalse, false)],
        FieldType::Text => {
            [Contains, Equals, StartsWith, EndsWith, Wildcard, Regex].into_iter().flat_map(|o| [(o, false), (o, true)]).collect()
        }
    }
}

/// How the conditions of a group combine; the discriminant is the index in the list of choices.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Combine {
    All,
    Any,
    /// A negated "any" group.
    None,
}

impl Combine {
    fn of(group: &RuleConditionGroup) -> Self {
        match (group.negate, group.mode) {
            (true, _) => Self::None,
            (false, RuleGroupMode::Any) => Self::Any,
            (false, RuleGroupMode::All) => Self::All,
        }
    }
    fn from_index(index: i32) -> Self {
        [Self::All, Self::Any, Self::None].get(index as usize).copied().unwrap_or(Self::All)
    }
    fn build(self, conditions: &[Row], groups: Vec<RuleConditionGroup>) -> RuleConditionGroup {
        RuleConditionGroup {
            mode: if self == Self::All { RuleGroupMode::All } else { RuleGroupMode::Any },
            negate: self == Self::None,
            conditions: conditions.iter().map(Row::build).collect(),
            groups,
        }
    }
}

/// The editor can show the conditions without losing anything: one level of groups and no "not all of" group.
fn is_representable(root: &RuleConditionGroup) -> bool {
    let plain = |g: &RuleConditionGroup| !(g.negate && g.mode == RuleGroupMode::All);
    let rows = root.conditions.len() + root.groups.iter().map(|g| g.conditions.len()).sum::<usize>() + root.groups.len();
    rows <= MAX_ROWS && plain(root) && root.groups.iter().all(|g| plain(g) && g.groups.is_empty())
}

/// One condition: field, operator, value.
#[derive(Clone, Debug)]
pub struct Row {
    field: RuleField,
    operator: Operator,
    operators: Vec<Operator>,
    /// Kept while the operators stay the same, so that the list control is not reset.
    names: ModelRc<SharedString>,
    header: String,
    value: String,
    match_case: bool,
    error: Option<String>,
}

impl Default for Row {
    fn default() -> Self {
        Self::new(&RuleCondition {
            field: RuleField::SenderAddress,
            operator: RuleOperator::Contains,
            value: String::new(),
            header_name: None,
            case_sensitive: false,
            negate: false,
        })
    }
}

impl Row {
    fn new(condition: &RuleCondition) -> Self {
        let mut row = Self {
            field: condition.field,
            operator: (condition.operator, condition.negate),
            operators: vec![],
            names: ModelRc::default(),
            header: condition.header_name.clone().unwrap_or_default(),
            value: condition.value.clone(),
            match_case: condition.case_sensitive,
            error: None,
        };
        row.rebuild_operators();
        row.error = row.check();
        row
    }

    fn kind(&self) -> FieldType {
        type_of(self.field)
    }

    /// Offers the operators of the field; the current one stays when it fits.
    fn rebuild_operators(&mut self) {
        let mut operators = operators_for(self.kind());
        if !operators.contains(&self.operator) {
            if operators.iter().any(|o| o.0 == self.operator.0) {
                // Valid, but not offered (a negated number or yes/no condition of an import): stays selectable.
                operators.push(self.operator);
            } else {
                self.operator = operators[0];
            }
        }
        if operators != self.operators {
            self.names = ui::texts(operators.iter().map(|o| text::operator(o.0, o.1)));
            self.operators = operators;
        }
    }

    fn edit(&mut self, item: &ConditionItem) {
        limit(&mut self.header, &item.header, 100);
        limit(&mut self.value, &item.value, 1000);
        self.match_case = item.match_case;
        if let Some(operator) = self.operators.get(item.operator as usize) {
            self.operator = *operator;
        }
        if let Some(field) = FIELDS.get(item.field as usize).filter(|f| **f != self.field) {
            self.field = *field;
            self.rebuild_operators();
        }
        self.error = self.check();
    }

    fn build(&self) -> RuleCondition {
        let kind = self.kind();
        RuleCondition {
            field: self.field,
            operator: self.operator.0,
            negate: self.operator.1,
            value: match kind {
                FieldType::Boolean => String::new(),
                FieldType::Number => self.value.trim().into(),
                FieldType::Text => self.value.clone(),
            },
            header_name: (self.field == RuleField::Header).then(|| self.header.trim().into()),
            case_sensitive: kind == FieldType::Text && self.match_case,
        }
    }

    /// The problem of the condition; never quotes the value.
    fn check(&self) -> Option<String> {
        if self.field == RuleField::Header && self.header.trim().is_empty() {
            return Some(tr("RuleValidation_HeaderNameMissing").into());
        }
        match self.kind() {
            FieldType::Boolean => return None,
            FieldType::Number => {
                let valid = self.value.trim().parse::<i64>().is_ok_and(|n| n >= 0);
                return (!valid).then(|| tr("RuleValidation_NumberInvalid").into());
            }
            FieldType::Text => {}
        }
        // An empty "contains" matches every message, but "is" with an empty value means "is empty".
        if self.value.is_empty() && self.operator.0 != RuleOperator::Equals {
            return Some(tr("RuleValidation_ValueMissing").into());
        }
        if !matches!(self.operator.0, RuleOperator::Regex | RuleOperator::Wildcard) {
            return None;
        }
        let options = RuleEvaluatorOptions::default();
        if self.value.encode_utf16().count() > options.max_pattern_length {
            return Some(trf("RuleValidation_PatternTooLong", &[&options.max_pattern_length.to_string()]));
        }
        let probe = MailRule {
            conditions: RuleConditionGroup { conditions: vec![self.build()], ..Default::default() },
            actions: vec![action(RuleActionKind::Flag, None)],
            ..MailRule::new(Uuid::nil(), "-")
        };
        validate_detailed(&probe, &options).iter().any(|p| p.is_error).then(|| tr("RuleValidation_RegexInvalid").into())
    }

    fn note(&self) -> String {
        let operator = match self.operator.0 {
            RuleOperator::Regex => trf("RuleEditor_RegexNote", &[REGEX_LIMIT_MS]),
            RuleOperator::Wildcard => tr("RuleEditor_WildcardNote").into(),
            _ => String::new(),
        };
        let field = match self.field {
            RuleField::Body => tr("RuleEditor_BodyNote"),
            RuleField::Header => tr("RuleEditor_HeaderNote"),
            _ => "",
        };
        format!("{operator} {field}").trim().into()
    }

    pub fn item(&self) -> ConditionItem {
        let kind = self.kind();
        ConditionItem {
            field: index_of(&FIELDS, &self.field),
            is_header: self.field == RuleField::Header,
            header: self.header.as_str().into(),
            operators: self.names.clone(),
            operator: index_of(&self.operators, &self.operator),
            has_value: kind != FieldType::Boolean,
            value: self.value.as_str().into(),
            watermark: if kind == FieldType::Number { "0" } else { tr("RuleEditor_ValueWatermark") }.into(),
            unit: match self.field {
                RuleField::SizeBytes => tr("RuleEditor_UnitBytes"),
                RuleField::AgeMinutes => tr("RuleEditor_UnitMinutes"),
                _ => "",
            }
            .into(),
            is_text: kind == FieldType::Text,
            match_case: self.match_case,
            error: self.error.as_deref().unwrap_or_default().into(),
            note: self.note().into(),
        }
    }
}

#[derive(Clone, Debug)]
pub struct Group {
    combine: Combine,
    pub rows: Vec<Row>,
}

impl Group {
    pub fn mode(&self) -> i32 {
        self.combine as i32
    }
}

fn index_of<T: PartialEq>(options: &[T], value: &T) -> i32 {
    options.iter().position(|o| o == value).map_or(-1, |i| i as i32)
}

/// Takes over a typed text up to its largest length. A longer stored text stays until it is edited.
fn limit(target: &mut String, typed: &str, max: usize) {
    if typed != target {
        *target = typed.chars().take(max).collect();
    }
}

fn action(kind: RuleActionKind, argument: Option<String>) -> RuleAction {
    RuleAction { kind, argument }
}

fn split_categories(text: &str) -> Vec<String> {
    let mut result: Vec<String> = vec![];
    for name in text.split(';').map(str::trim).filter(|n| !n.is_empty()) {
        if !result.iter().any(|r| r == name) {
            result.push(name.into());
        }
    }
    result
}

/// "As in the settings" and the sounds of the system; a rule that plays a sound is never silent.
pub fn sound_names() -> Vec<&'static str> {
    crate::account_form::sound_options().into_iter().filter(|o| o.0 != Some("")).map(|o| o.1).collect()
}

fn sound_index(name: &str) -> i32 {
    // An unknown name is played as the standard sound.
    if name.trim().is_empty() { 0 } else { index_of(&sounds::ALL, &sounds::resolve(Some(name.trim()))) + 1 }
}

/// The choices of the editor, each wider than the one before.
pub const REACHES: [RuleReach; 3] = [RuleReach::New, RuleReach::Unread, RuleReach::All];

/// What the editors of a window share.
#[derive(Clone, Debug, Default)]
pub struct Context {
    pub accounts: Vec<AccountSettings>,
    /// Most messages that rules move per account and run.
    pub cap: i32,
    /// At least one account can report spam.
    pub report_spam: bool,
    /// Agents and consents as stored.
    pub agents: RefCell<AgentSettings>,
    /// Kinds of agents that this version can reach.
    pub agent_kinds: Vec<String>,
    /// Accounts whose messages must not be handed over.
    pub without_handoff: Vec<AccountId>,
}

impl Context {
    /// Why a message of the account would not be handed over by the rule, with the consents of `agents`.
    pub fn check_handoff(&self, agents: &AgentSettings, account: &AccountSettings, rule: &MailRule) -> Option<HandoffBlock> {
        let supported = |a: &AccountSettings| !self.without_handoff.contains(&a.id);
        agents::check(agents, account, rule, supported, |kind| self.agent_kinds.iter().any(|k| k == kind)).err()
    }
}

struct Scope {
    id: AccountId,
    item: RuleAccount,
}

/// Unchanged conditions, actions and accounts are saved exactly as loaded, so that renaming a rule does not make it run
/// again on messages it has already handled.
pub struct Editor {
    context: Rc<Context>,
    /// As stored, or as created for a new rule.
    original: MailRule,
    /// What saving would write directly after loading.
    baseline: MailRule,
    is_new: bool,
    enabled: bool,
    fields: RuleFields,
    sound: String,
    scope: Vec<Scope>,
    /// Accounts that no longer exist stay, so that the rule never widens to all accounts.
    unknown: Vec<AccountId>,
    conditions: Vec<Row>,
    groups: Vec<Group>,
    complex: bool,
    touched: bool,
    destructive: Vec<Option<RuleActionKind>>,
    /// The offered agents; the one of the rule stays when it is no longer set up.
    handoffs: Vec<Option<Uuid>>,
    /// The consent of this rule while it is edited. It is a hash of the rule, so that a changed rule needs a new one.
    agents: AgentSettings,
    baseline_allowed: bool,
    folders: Vec<MailFolder>,
    folder_status: &'static str,
    errors: Vec<String>,
    notices: Vec<String>,
    caption: String,
    /// The whole rule in words, shown when the mouse rests on it.
    tip: String,
    search_text: String,
    dirty: bool,
}

impl Editor {
    pub fn new(rule: MailRule, context: Rc<Context>, is_new: bool) -> Self {
        let colors = palette::resolve_accounts(&context.accounts);
        let scope = context
            .accounts
            .iter()
            .map(|a| Scope {
                id: a.id,
                item: RuleAccount {
                    name: clean_single_line(&a.display_name, 100).into(),
                    color: colors.get(&a.id).and_then(|c| ui::color(c)).unwrap_or_default(),
                    selected: rule.account_scope.contains(&a.id),
                },
            })
            .collect();
        let unknown = rule.account_scope.iter().copied().filter(|id| context.accounts.iter().all(|a| a.id != *id)).collect();
        let complex = !is_representable(&rule.conditions);
        let (mut conditions, mut groups, mut combine) = (vec![], vec![], Combine::All);
        if !complex {
            combine = Combine::of(&rule.conditions);
            let rows = |group: &RuleConditionGroup| group.conditions.iter().map(Row::new).collect::<Vec<_>>();
            conditions = rows(&rule.conditions);
            groups = rule.conditions.groups.iter().map(|g| Group { combine: Combine::of(g), rows: rows(g) }).collect();
            if is_new && conditions.is_empty() && groups.is_empty() {
                conditions.push(Row::default());
            }
        }

        let find = |kind| rule.actions.iter().find(|a| a.kind == kind);
        let has = |kind| find(kind).is_some();
        let argument = |a: Option<&RuleAction>| a.and_then(|a| a.argument.clone());
        let moving = rule.actions.iter().find(|a| a.kind.is_destructive());
        let mut destructive = vec![None, Some(RuleActionKind::MoveToTrash), Some(RuleActionKind::MoveToFolder)];
        if context.report_spam || moving.is_some_and(|a| a.kind == RuleActionKind::ReportSpam) {
            destructive.push(Some(RuleActionKind::ReportSpam));
        }
        destructive.push(Some(RuleActionKind::DeletePermanently));
        let categories: Vec<_> = rule
            .actions
            .iter()
            .filter(|a| a.kind == RuleActionKind::AssignCategory)
            .map(|a| a.argument.clone().unwrap_or_default())
            .collect();
        let sound = argument(find(RuleActionKind::PlaySound)).unwrap_or_default();
        let agents = context.agents.borrow().clone();
        let chosen = rule.agent_handoff.as_ref().map(|h| h.target_id);
        let available = agents.targets.iter().filter(|t| context.agent_kinds.contains(&t.kind)).map(|t| t.id);
        let mut handoffs: Vec<_> = [None].into_iter().chain(available.map(Some)).collect();
        if !handoffs.contains(&chosen) {
            handoffs.push(chosen);
        }
        let fields = RuleFields {
            name: rule.name.as_str().into(),
            selected_accounts: i32::from(!rule.account_scope.is_empty()),
            active: i32::from(rule.mode == RuleExecutionMode::Active),
            reach: index_of(&REACHES, &rule.applies_to),
            stop: rule.stop_processing,
            root_mode: combine as i32,
            highlight: has(RuleActionKind::Highlight),
            color: argument(find(RuleActionKind::Highlight)).unwrap_or_else(|| palette::COLORS[0].into()).into(),
            categorize: !categories.is_empty(),
            categories: categories.join("; ").into(),
            silence: has(RuleActionKind::SuppressNotification),
            play_sound: has(RuleActionKind::PlaySound),
            sound: sound_index(&sound),
            protect: has(RuleActionKind::Protect),
            mark_deletion: has(RuleActionKind::MarkForDeletion),
            flag: has(RuleActionKind::Flag),
            mark_read: has(RuleActionKind::MarkRead),
            destructive: index_of(&destructive, &moving.map(|a| a.kind)),
            folder: argument(moving.filter(|a| a.kind == RuleActionKind::MoveToFolder)).unwrap_or_default().into(),
            authorized: rule.destructive_actions_authorized,
            handoff: index_of(&handoffs, &chosen),
            handoff_text: rule.agent_handoff.as_ref().is_some_and(|h| h.include_text),
            handoff_attachments: rule.agent_handoff.as_ref().is_some_and(|h| h.include_attachments),
            handoff_allowed: agents.allows_rule(&rule),
        };
        let mut editor = Self {
            context,
            baseline: rule.clone(),
            is_new,
            enabled: rule.is_enabled,
            original: rule,
            fields,
            sound,
            scope,
            unknown,
            conditions,
            groups,
            complex,
            touched: false,
            destructive,
            handoffs,
            agents,
            baseline_allowed: false,
            folders: vec![],
            folder_status: "",
            errors: vec![],
            notices: vec![],
            caption: String::new(),
            tip: String::new(),
            search_text: String::new(),
            dirty: false,
        };
        editor.baseline = editor.build();
        editor.baseline_allowed = editor.agents.allows_rule(&editor.baseline);
        editor.refresh();
        editor
    }

    pub fn id(&self) -> Uuid {
        self.original.id
    }
    pub fn is_new(&self) -> bool {
        self.is_new
    }
    pub fn is_dirty(&self) -> bool {
        self.dirty
    }
    pub fn fields(&self) -> &RuleFields {
        &self.fields
    }
    pub fn conditions(&self) -> &[Row] {
        &self.conditions
    }
    pub fn groups(&self) -> &[Group] {
        &self.groups
    }
    pub fn errors(&self) -> &[String] {
        &self.errors
    }
    pub fn notices(&self) -> &[String] {
        &self.notices
    }
    pub fn accounts(&self) -> Vec<RuleAccount> {
        self.scope.iter().map(|s| s.item.clone()).collect()
    }
    pub fn folder_names(&self) -> Vec<SharedString> {
        self.folders.iter().map(|f| clean_single_line(&f.display_name, 200).into()).collect()
    }
    pub fn destructive_names(&self) -> Vec<SharedString> {
        self.destructive.iter().map(|k| k.map_or_else(|| tr("RuleEditor_DestructiveNone"), text::action).into()).collect()
    }

    pub fn list_name(&self) -> String {
        let name = clean_single_line(&self.fields.name, 200);
        if name.is_empty() { tr("Rules_Unnamed").into() } else { name }
    }

    /// The chosen action that moves mail; only one per message is ever executed.
    pub fn moving(&self) -> Option<RuleActionKind> {
        self.destructive.get(self.fields.destructive as usize).copied().flatten()
    }

    fn reach(&self) -> RuleReach {
        REACHES.get(self.fields.reach as usize).copied().unwrap_or_default()
    }

    /// Every word of the search is in the name, the conditions, the actions or the accounts of the rule.
    pub fn matches(&self, search: &str) -> bool {
        search.to_lowercase().split_whitespace().all(|word| self.search_text.contains(word))
    }

    /// What the user has to confirm before the rule, as it is written now, acts on its own; `None` when it is harmless or
    /// was already stored like this.
    pub fn new_risk(&self) -> Option<String> {
        self.risk(&self.build(), if self.is_new { None } else { Some(&self.original) })
    }

    /// The same when only the check box of the list turns the stored rule on.
    pub fn risk_when_enabled(&self) -> Option<String> {
        self.risk(&MailRule { is_enabled: true, ..self.original.clone() }, None)
    }

    fn risk(&self, rule: &MailRule, stored: Option<&MailRule>) -> Option<String> {
        let moves = rule.actions.iter().any(|a| a.kind.is_destructive());
        let acts = |r: &MailRule| r.is_enabled && r.mode == RuleExecutionMode::Active && r.destructive_actions_authorized;
        let (permanent, wide) = (rule.deletes_permanently(), rule.applies_to != RuleReach::New);
        if !(moves && acts(rule) && (permanent || wide)) {
            return None;
        }
        // The name, the order and the actions in this application make no difference.
        let moving = |r: &MailRule| r.actions.iter().find(|a| a.kind.is_destructive()).cloned();
        let same = |s: &MailRule| {
            acts(s)
                && moving(s) == moving(rule)
                && s.applies_to == rule.applies_to
                && s.conditions == rule.conditions
                && s.account_scope == rule.account_scope
        };
        if stored.is_some_and(same) {
            return None;
        }
        let parts = [
            (true, trf("Rules_RiskMessage", &[&clean_single_line(&rule.name, 200)])),
            (true, text::conditions(&rule.conditions, 600)),
            (true, format!("→ {}", text::actions(&rule.actions))),
            (permanent, tr("Rules_RiskPermanent").into()),
            (wide, tr("RuleEditor_ReachWarning").into()),
        ];
        Some(parts.into_iter().filter(|p| p.0).map(|p| p.1).collect::<Vec<_>>().join("\n\n"))
    }

    /// The chosen agent.
    fn handoff(&self) -> Option<Uuid> {
        self.handoffs.get(self.fields.handoff as usize).copied().flatten()
    }
    /// What the agent gets, in full sentences.
    fn handoff_data(&self) -> String {
        let parts = [
            (true, "RuleEditor_HandoffData"),
            (self.fields.handoff_text, "RuleEditor_HandoffDataText"),
            (self.fields.handoff_attachments, "RuleEditor_HandoffDataAttachments"),
            (true, "Agents_DataWarning"),
        ];
        parts.into_iter().filter(|p| p.0).map(|p| tr(p.1)).collect::<Vec<_>>().join(" ")
    }
    pub fn handoff_names(&self) -> Vec<SharedString> {
        let name = |id: &Option<Uuid>| match id {
            None => tr("RuleEditor_HandoffNone").into(),
            Some(id) => text::agent_name(self.agents.target(*id)).into(),
        };
        self.handoffs.iter().map(name).collect()
    }
    /// The user allowed the rule, as it is shown, to hand messages over.
    pub fn handoff_allowed(&self) -> bool {
        self.fields.handoff_allowed
    }

    fn swatch(&self) -> Option<slint::Color> {
        self.fields.highlight.then(|| ui::color(&self.fields.color)).flatten()
    }

    // ----- Editing ---------------------------------------------------------------------------------------------------

    pub fn edit(&mut self, mut fields: RuleFields) {
        let old = &self.fields;
        for (new, old, max) in [
            (&mut fields.name, &old.name, 200),
            (&mut fields.color, &old.color, 7),
            (&mut fields.categories, &old.categories, 300),
            (&mut fields.folder, &old.folder, 500),
        ] {
            if new != old && new.chars().count() > max {
                *new = new.chars().take(max).collect::<String>().into();
            }
        }
        if fields.destructive != old.destructive || fields.folder != old.folder || fields.reach > old.reach {
            // Allowing "move to Trash" never allows "report as spam", one target folder never allows another, and what is
            // allowed for new messages is not allowed for those that are already there.
            fields.authorized = false;
        }
        self.touched |= fields.root_mode != old.root_mode;
        if fields.sound != old.sound {
            self.sound =
                usize::try_from(fields.sound - 1).ok().and_then(|i| sounds::ALL.get(i)).copied().unwrap_or_default().into();
        }
        let consent = fields.handoff_allowed != old.handoff_allowed;
        self.fields = fields;
        if consent {
            let rule = self.build();
            self.agents.allow_rule(&rule, self.fields.handoff_allowed);
        }
        self.refresh();
    }

    /// The agents or the allowed accounts were changed elsewhere.
    pub fn agents_changed(&mut self) {
        self.refresh();
    }

    pub fn set_enabled(&mut self, enabled: bool) {
        self.enabled = enabled;
        self.refresh();
    }

    pub fn toggle_account(&mut self, index: usize, selected: bool) {
        if let Some(scope) = self.scope.get_mut(index) {
            scope.item.selected = selected;
            self.refresh();
        }
    }

    fn rows(&mut self, group: Option<usize>) -> Option<&mut Vec<Row>> {
        match group {
            None => Some(&mut self.conditions),
            Some(index) => self.groups.get_mut(index).map(|g| &mut g.rows),
        }
    }

    fn change_conditions(&mut self, group: Option<usize>, change: impl FnOnce(&mut Vec<Row>)) {
        if let Some(rows) = self.rows(group) {
            change(rows);
            self.touched = true;
            self.refresh();
        }
    }

    /// `None` = the conditions outside of the groups.
    pub fn add_condition(&mut self, group: Option<usize>) {
        self.change_conditions(group, |rows| rows.push(Row::default()));
    }

    pub fn edit_condition(&mut self, group: Option<usize>, index: usize, item: &ConditionItem) {
        self.change_conditions(group, |rows| {
            if let Some(row) = rows.get_mut(index) {
                row.edit(item);
            }
        });
    }

    pub fn remove_condition(&mut self, group: Option<usize>, index: usize) {
        self.change_conditions(group, |rows| {
            if index < rows.len() {
                rows.remove(index);
            }
        });
    }

    pub fn add_group(&mut self) {
        self.groups.push(Group { combine: Combine::Any, rows: vec![Row::default()] });
        self.change_conditions(None, |_| ());
    }

    pub fn edit_group(&mut self, index: usize, mode: i32) {
        if let Some(group) = self.groups.get_mut(index) {
            group.combine = Combine::from_index(mode);
            self.change_conditions(None, |_| ());
        }
    }

    pub fn remove_group(&mut self, index: usize) {
        if index < self.groups.len() {
            self.groups.remove(index);
            self.change_conditions(None, |_| ());
        }
    }

    /// Drops conditions that the editor cannot show and starts with one empty condition.
    pub fn replace_conditions(&mut self) {
        self.complex = false;
        self.groups.clear();
        self.change_conditions(None, |rows| *rows = vec![Row::default()]);
    }

    // ----- Folders ---------------------------------------------------------------------------------------------------

    /// The account whose folders can be offered: folder ids belong to one account.
    pub fn folder_account(&mut self) -> Option<AccountSettings> {
        let all = self.fields.selected_accounts == 0;
        let mut accounts = self.scope.iter().filter(|s| all || s.item.selected);
        let account = accounts.next().filter(|_| accounts.next().is_none()).map(|s| s.id);
        self.folder_status = if account.is_some() { "RuleEditor_FoldersLoading" } else { "RuleEditor_FoldersNeedOneAccount" };
        self.context.accounts.iter().find(|a| Some(a.id) == account).cloned()
    }

    /// `None` = they could not be loaded.
    pub fn set_folders(&mut self, folders: Option<Vec<MailFolder>>) {
        let Some(mut folders) = folders else {
            self.folder_status = "RuleEditor_FoldersFailed";
            return;
        };
        folders.retain(|f| f.kind == FolderKind::Folder);
        folders.sort_by_cached_key(|f| f.display_name.to_lowercase());
        self.folder_status = if folders.is_empty() { "RuleEditor_FoldersNone" } else { "" };
        self.folders = folders;
    }

    pub fn pick_folder(&mut self, index: usize) {
        if let Some(folder) = self.folders.get(index) {
            self.fields.folder = folder.id.as_str().into();
            self.refresh();
        }
    }

    // ----- Building and checking -------------------------------------------------------------------------------------

    /// The rule as it would be saved; the authorization is kept only while an action that moves mail is chosen.
    pub fn build(&self) -> MailRule {
        let mut actions = self.build_actions();
        let sorted = |actions: &[RuleAction]| {
            let mut keys: Vec<_> = actions.iter().map(|a| (a.kind as i32, a.argument.clone().unwrap_or_default())).collect();
            keys.sort();
            keys
        };
        if sorted(&actions) == sorted(&self.original.actions) {
            actions = self.original.actions.clone();
        }
        let mut scope = vec![];
        if self.fields.selected_accounts == 1 {
            scope.extend(self.scope.iter().filter(|s| s.item.selected).map(|s| s.id));
            scope.extend(&self.unknown);
        }
        let stored = &self.original.account_scope;
        if scope.len() == stored.len() && scope.iter().all(|id| stored.contains(id)) {
            scope = stored.clone();
        }
        let conditions = if self.complex || !(self.touched || self.is_new) {
            self.original.conditions.clone()
        } else {
            let groups = self.groups.iter().map(|g| g.combine.build(&g.rows, vec![])).collect();
            Combine::from_index(self.fields.root_mode).build(&self.conditions, groups)
        };
        MailRule {
            id: self.original.id,
            order: self.original.order,
            name: self.fields.name.trim().into(),
            is_enabled: self.enabled,
            stop_processing: self.fields.stop,
            applies_to: self.reach(),
            mode: if self.fields.active == 1 { RuleExecutionMode::Active } else { RuleExecutionMode::Simulation },
            destructive_actions_authorized: self.moving().is_some() && self.fields.authorized,
            account_scope: scope,
            conditions,
            actions,
            agent_handoff: self.handoff().map(|target_id| RuleHandoff {
                target_id,
                include_text: self.fields.handoff_text,
                include_attachments: self.fields.handoff_attachments,
            }),
        }
    }

    fn build_actions(&self) -> Vec<RuleAction> {
        let f = &self.fields;
        let mut actions = vec![];
        let mut add = |chosen: bool, kind, argument| {
            if chosen {
                actions.push(action(kind, argument));
            }
        };
        add(f.protect, RuleActionKind::Protect, None);
        add(
            f.highlight,
            RuleActionKind::Highlight,
            Some(palette::normalize(Some(&f.color)).unwrap_or_else(|| f.color.trim().into())),
        );
        for category in split_categories(&f.categories) {
            add(f.categorize, RuleActionKind::AssignCategory, Some(category));
        }
        add(f.silence, RuleActionKind::SuppressNotification, None);
        add(f.play_sound, RuleActionKind::PlaySound, Some(self.sound.trim().to_owned()).filter(|s| !s.is_empty()));
        add(f.flag, RuleActionKind::Flag, None);
        add(f.mark_read, RuleActionKind::MarkRead, None);
        add(f.mark_deletion, RuleActionKind::MarkForDeletion, None);
        if let Some(kind) = self.moving() {
            add(true, kind, (kind == RuleActionKind::MoveToFolder).then(|| f.folder.trim().into()));
        }
        actions
    }

    fn refresh(&mut self) {
        let rule = self.build();
        self.fields.handoff_allowed = self.agents.allows_rule(&rule);
        self.errors = self.find_errors(&rule);
        self.notices = self.find_notices(&rule);
        let handoff = self.handoff().map(|id| text::handoff(self.agents.target(id)));
        self.caption = match &handoff {
            Some(handoff) if rule.actions.is_empty() => handoff.clone(),
            Some(handoff) => format!("{}, {handoff}", text::compact_actions(&rule.actions)),
            None => text::compact_actions(&rule.actions),
        };
        let actions = (handoff.is_none() || !rule.actions.is_empty()).then(|| text::actions(&rule.actions));
        let lines = [Some(text::whole_conditions(&rule.conditions)), actions, handoff];
        self.tip = lines.into_iter().flatten().collect::<Vec<_>>().join("\n→ ");
        let accounts = self.scope.iter().filter(|s| rule.account_scope.contains(&s.id)).map(|s| s.item.name.as_str());
        self.search_text =
            [rule.name.as_str(), &self.tip].into_iter().chain(accounts).collect::<Vec<_>>().join("\n").to_lowercase();
        self.dirty = self.is_new || rule != self.baseline || self.fields.handoff_allowed != self.baseline_allowed;
    }

    fn find_errors(&self, rule: &MailRule) -> Vec<String> {
        let f = &self.fields;
        let empty_group = self.groups.iter().any(|g| g.rows.is_empty());
        let mut rows = self.conditions.iter().chain(self.groups.iter().flat_map(|g| &g.rows)).peekable();
        let no_conditions = rows.peek().is_none();
        let no_account = f.selected_accounts == 1 && self.unknown.is_empty() && !self.scope.iter().any(|s| s.item.selected);
        let checks = [
            (f.name.trim().is_empty(), "RuleValidation_NameEmpty"),
            (no_account, "RuleValidation_NoAccountSelected"),
            (!self.complex && no_conditions, "RuleValidation_NoConditions"),
            (!self.complex && rows.any(|r| r.error.is_some()), "RuleValidation_ConditionErrors"),
            (!self.complex && empty_group, "RuleValidation_EmptyGroup"),
            (rule.actions.is_empty() && rule.agent_handoff.is_none(), "RuleValidation_NoActions"),
            (f.highlight && palette::normalize(Some(&f.color)).is_none(), "RuleValidation_ColorInvalid"),
            (f.categorize && split_categories(&f.categories).is_empty(), "RuleValidation_CategoryMissing"),
            (self.moving() == Some(RuleActionKind::MoveToFolder) && f.folder.trim().is_empty(), "RuleValidation_FolderMissing"),
        ];
        let errors: Vec<_> = checks.into_iter().filter(|c| c.0).map(|c| tr(c.1).to_owned()).collect();
        if !errors.is_empty() {
            return errors;
        }
        // The check of the rule engine decides; its text describes only the configuration of the rule.
        let problems = validate_detailed(rule, &RuleEvaluatorOptions::default());
        problems.into_iter().filter(|p| p.is_error).map(|p| trf("RuleValidation_Other", &[&p.message])).collect()
    }

    fn find_notices(&self, rule: &MailRule) -> Vec<String> {
        let moving = self.moving().is_some();
        let handoff = rule.agent_handoff.is_some();
        let stored = self.context.agents.borrow();
        let in_scope = |a: &&AccountSettings| rule.account_scope.is_empty() || rule.account_scope.contains(&a.id);
        let allowed = |a: &AccountSettings| !self.context.without_handoff.contains(&a.id) && stored.allows_account(a);
        let any_account = self.context.accounts.iter().filter(in_scope).any(allowed);
        let checks = [
            (moving && self.fields.active == 1 && !self.fields.authorized, "RuleNotice_NotAuthorized"),
            (moving && self.fields.protect, "RuleNotice_ProtectAndDestructive"),
            (handoff && self.fields.active == 1 && !self.fields.handoff_allowed, "RuleNotice_HandoffNotAllowed"),
            (handoff && !stored.enabled, "RuleNotice_HandoffTurnedOff"),
            (handoff && stored.enabled && !any_account, "RuleNotice_HandoffNoAccount"),
            (!self.enabled, "RuleNotice_Disabled"),
        ];
        checks.into_iter().filter(|c| c.0).map(|c| tr(c.1).to_owned()).collect()
    }

    // ----- Saving ----------------------------------------------------------------------------------------------------

    fn reload(&mut self, rule: MailRule, is_new: bool) {
        let folders = std::mem::take(&mut self.folders);
        *self = Self { folders, ..Self::new(rule, self.context.clone(), is_new) };
    }

    pub fn revert(&mut self) {
        self.reload(self.original.clone(), self.is_new);
    }

    /// `written` was built by this editor and is now stored as `stored`. Edits made in the meantime stay unsaved.
    pub fn mark_saved(&mut self, written: &MailRule, stored: MailRule) {
        if self.build() == *written {
            return self.reload(stored, false);
        }
        self.is_new = false;
        self.touched = true;
        self.baseline_allowed = self.context.agents.borrow().allows_rule(&stored);
        self.baseline = stored.clone();
        self.original = stored;
        self.refresh();
    }

    /// Only the enabled state was stored; other edits stay.
    pub fn accept_enabled(&mut self, enabled: bool) {
        self.original.is_enabled = enabled;
        self.baseline.is_enabled = enabled;
        self.refresh();
    }

    // ----- Presentation ----------------------------------------------------------------------------------------------

    pub fn item(&self) -> RuleItem {
        let active = self.fields.active == 1;
        let swatch = self.swatch();
        RuleItem {
            name: self.list_name().into(),
            caption: self.caption.as_str().into(),
            tip: self.tip.as_str().into(),
            enabled: self.enabled,
            active,
            mode: tr(if active { "Rules_Badge_Active" } else { "Rules_Badge_Simulation" }).into(),
            destructive: match (self.moving(), self.fields.authorized) {
                (None, _) => "",
                (Some(RuleActionKind::DeletePermanently), true) => tr("Rules_Badge_Permanent"),
                (Some(RuleActionKind::DeletePermanently), false) => tr("Rules_Badge_PermanentNotAuthorized"),
                (_, true) => tr("Rules_Badge_Destructive"),
                (_, false) => tr("Rules_Badge_DestructiveNotAuthorized"),
            }
            .into(),
            destructive_warning: self.moving().is_some() && self.fields.authorized,
            has_swatch: swatch.is_some(),
            swatch: swatch.unwrap_or_default(),
            dirty: self.dirty,
        }
    }

    pub fn detail(&self) -> RuleDetail {
        let (swatch, moving) = (self.swatch(), self.moving());
        let permanent = moving == Some(RuleActionKind::DeletePermanently);
        let key = if permanent { "RuleEditor_PermanentWarning" } else { "RuleEditor_DestructiveWarning" };
        let mut warning = trf(key, &[&self.context.cap.to_string()]);
        if moving == Some(RuleActionKind::MoveToTrash) {
            warning = format!("{warning} {}", tr("RuleEditor_DestructiveTrashNote"));
        }
        let wide = self.reach() != RuleReach::New;
        if wide {
            warning = format!("{warning} {}", tr("RuleEditor_ReachWarning"));
        }
        let changes_server = self.fields.flag || self.fields.mark_read || moving.is_some();
        RuleDetail {
            id: self.id().to_string().into(),
            name: self.list_name().into(),
            has_swatch: swatch.is_some(),
            swatch: swatch.unwrap_or_default(),
            dirty: self.dirty,
            unknown_accounts: match self.unknown.len() {
                0 => String::new(),
                count => trf("RuleEditor_UnknownScopeAccounts", &[&count.to_string()]),
            }
            .into(),
            complex: self.complex,
            complex_text: if self.complex { text::conditions(&self.original.conditions, 2000) } else { String::new() }.into(),
            has_destructive: moving.is_some(),
            to_folder: moving == Some(RuleActionKind::MoveToFolder),
            authorization: tr(match moving {
                Some(RuleActionKind::MoveToFolder) => "RuleEditor_Authorize_MoveToFolder",
                Some(RuleActionKind::ReportSpam) => "RuleEditor_Authorize_ReportSpam",
                Some(RuleActionKind::DeletePermanently) => "RuleEditor_Authorize_DeletePermanently",
                _ => "RuleEditor_Authorize_MoveToTrash",
            })
            .into(),
            warning_title: tr(if permanent { "RuleEditor_PermanentTitle" } else { "RuleEditor_DestructiveTitle" }).into(),
            reach_help: tr(if wide { "RuleEditor_ReachHelpWide" } else { "RuleEditor_ReachHelpNew" }).into(),
            warning: warning.into(),
            server_note: self.fields.active == 0 && changes_server,
            show_handoff: self.handoffs.len() > 1,
            has_handoff: self.handoff().is_some(),
            handoff_data: self.handoff_data().into(),
            handoff_consent: match self.handoff() {
                Some(id) => trf("RuleEditor_HandoffAllow", &[&text::agent_name(self.agents.target(id))]),
                None => String::new(),
            }
            .into(),
            folder_status: if self.folder_status.is_empty() { "" } else { tr(self.folder_status) }.into(),
        }
    }
}

#[cfg(test)]
pub mod testing {
    use super::*;

    pub fn condition(field: RuleField, operator: RuleOperator, value: &str) -> RuleCondition {
        RuleCondition { field, operator, value: value.into(), header_name: None, case_sensitive: false, negate: false }
    }

    /// A rule with one condition; without actions it highlights.
    pub fn rule(name: &str, order: i32, actions: &[(RuleActionKind, Option<&str>)]) -> MailRule {
        let actions = if actions.is_empty() { &[(RuleActionKind::Highlight, Some("#2E7D32"))] } else { actions };
        MailRule {
            order,
            conditions: RuleConditionGroup {
                conditions: vec![condition(RuleField::Subject, RuleOperator::Contains, name)],
                ..Default::default()
            },
            actions: actions.iter().map(|(kind, argument)| action(*kind, argument.map(str::to_owned))).collect(),
            ..MailRule::new(Uuid::new_v4(), name)
        }
    }

    impl Editor {
        pub fn change(&mut self, edit: impl FnOnce(&mut RuleFields)) {
            let mut fields = self.fields.clone();
            edit(&mut fields);
            self.edit(fields);
        }
        pub fn change_condition(&mut self, group: Option<usize>, index: usize, edit: impl FnOnce(&mut ConditionItem)) {
            let mut item = self.rows(group).unwrap()[index].item();
            edit(&mut item);
            self.edit_condition(group, index, &item);
        }
        pub fn choose_moving(&mut self, kind: Option<RuleActionKind>) {
            let index = index_of(&self.destructive, &kind);
            assert!(index >= 0, "{kind:?} is not offered");
            self.change(|f| f.destructive = index);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{testing::*, *};
    use crate::strings::{Language, test_language};
    use mailmonitor_core::{accounts::MailProtocol, rules::fingerprint};
    use slint::Model;

    fn context(cap: i32, report_spam: bool) -> Rc<Context> {
        let accounts = ["Personal", "Work"].map(|n| AccountSettings::new(AccountId::new_random(), n, MailProtocol::Imap)).into();
        Rc::new(Context { accounts, cap, report_spam, ..Default::default() })
    }
    fn editor(rule: MailRule) -> Editor {
        Editor::new(rule, context(25, false), false)
    }
    fn said(key: &str) -> Vec<String> {
        vec![tr(key).into()]
    }
    fn change(row: &mut Row, edit: impl FnOnce(&mut ConditionItem)) {
        let mut item = row.item();
        edit(&mut item);
        row.edit(&item);
    }
    fn set_field(row: &mut Row, field: RuleField) {
        change(row, |i| i.field = index_of(&FIELDS, &field));
    }
    fn set_operator(row: &mut Row, operator: Operator) {
        let index = index_of(&row.operators, &operator);
        assert!(index >= 0);
        change(row, |i| i.operator = index);
    }

    fn agent_context() -> (Rc<Context>, Uuid) {
        let target = agents::AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "test".into() };
        let id = target.id;
        let later = agents::AgentTarget { id: Uuid::new_v4(), name: "Later".into(), kind: "later".into() };
        let agents = AgentSettings { targets: vec![target, later], ..Default::default() };
        let context = Context { agents: RefCell::new(agents), agent_kinds: vec!["test".into()], ..(*context(25, false)).clone() };
        (Rc::new(context), id)
    }

    #[test]
    fn the_consent_for_an_agent_ends_with_every_change_of_the_rule() {
        let _language = test_language(Language::English);
        let (context, target) = agent_context();
        let mut editor = Editor::new(rule("a", 0, &[]), context, false);
        assert_eq!(editor.handoff_names(), [tr("RuleEditor_HandoffNone"), "Dot"], "only agents that can be reached");
        assert!(editor.detail().show_handoff && !editor.detail().has_handoff);
        editor.change(|f| f.handoff_allowed = true);
        assert!(!editor.handoff_allowed() && !editor.is_dirty(), "nothing to allow without an agent");

        editor.change(|f| (f.handoff, f.active) = (1, 1));
        assert_eq!(editor.build().agent_handoff, Some(RuleHandoff::new(target)));
        assert!(!editor.handoff_allowed());
        let missing = tr("RuleNotice_HandoffNotAllowed").to_owned();
        assert_eq!(editor.notices(), [missing.clone(), tr("RuleNotice_HandoffTurnedOff").into()]);
        let changes: [fn(&mut Editor); 7] = [
            |e| e.change_condition(None, 0, |c| c.value = "other".into()),
            |e| e.change(|f| f.mark_read = true),
            |e| e.change(|f| f.active = 0),
            |e| {
                e.change(|f| f.selected_accounts = 1);
                e.toggle_account(0, true);
            },
            |e| e.change(|f| f.handoff_text = !f.handoff_text),
            |e| e.change(|f| f.handoff_attachments = !f.handoff_attachments),
            |e| e.change(|f| f.handoff = 0),
        ];
        for change in changes {
            editor.change(|f| (f.handoff, f.handoff_allowed) = (1, false));
            editor.change(|f| f.handoff_allowed = true);
            assert!(editor.handoff_allowed() && !editor.notices().contains(&missing));
            editor.change(|f| f.name = "renamed".into());
            editor.set_enabled(false);
            assert!(editor.handoff_allowed(), "neither the name nor the enabled state matters");
            change(&mut editor);
            assert!(!editor.handoff_allowed());
        }
    }

    #[test]
    fn the_consent_says_what_the_agent_gets() {
        let _language = test_language(Language::English);
        let (context, target) = agent_context();
        let mut editor = Editor::new(rule("a", 0, &[]), context, false);
        editor.change(|f| f.handoff = 1);
        let says = |editor: &Editor, key: &str| editor.detail().handoff_data.contains(tr(key));
        let (text, attachments) = ("RuleEditor_HandoffDataText", "RuleEditor_HandoffDataAttachments");
        assert!(says(&editor, "RuleEditor_HandoffData") && !says(&editor, text) && !says(&editor, attachments));
        editor.change(|f| f.handoff_attachments = true);
        assert!(!says(&editor, text) && says(&editor, attachments));
        editor.change(|f| f.handoff_text = true);
        assert!(says(&editor, text) && says(&editor, attachments) && says(&editor, "Agents_DataWarning"));
        let expected = RuleHandoff { target_id: target, include_text: true, include_attachments: true };
        assert_eq!(editor.build().agent_handoff, Some(expected));
    }

    #[test]
    fn only_the_consent_makes_a_rule_unsaved() {
        let _language = test_language(Language::English);
        let (context, target) = agent_context();
        let stored = MailRule { agent_handoff: Some(RuleHandoff::new(target)), actions: vec![], ..rule("a", 0, &[]) };
        let mut editor = Editor::new(stored.clone(), context.clone(), false);
        assert!(editor.errors().is_empty(), "handing over is enough: {:?}", editor.errors());
        assert_eq!(editor.item().caption, "Hand over to: Dot");
        editor.change(|f| f.handoff_allowed = true);
        assert!(editor.is_dirty());
        assert_eq!(editor.build(), stored);
        context.agents.borrow_mut().allow_rule(&stored, true);
        editor.mark_saved(&stored, stored.clone());
        assert!(editor.handoff_allowed() && !editor.is_dirty());
        editor.change(|f| f.handoff_allowed = false);
        assert!(editor.is_dirty());
        editor.revert();
        assert!(editor.handoff_allowed() && !editor.is_dirty());
    }

    #[test]
    fn the_agent_of_a_rule_stays_when_it_is_no_longer_set_up() {
        let _language = test_language(Language::English);
        let handoff = Some(RuleHandoff { include_text: true, ..RuleHandoff::new(Uuid::new_v4()) });
        let stored = MailRule { agent_handoff: handoff.clone(), ..rule("a", 0, &[]) };
        let mut editor = editor(stored);
        assert_eq!(editor.handoff_names(), [tr("RuleEditor_HandoffNone"), tr("RuleEditor_HandoffUnknown")]);
        assert_eq!(editor.build().agent_handoff, handoff);
        editor.change(|f| f.handoff_allowed = true);
        assert!(!editor.handoff_allowed(), "an unknown agent cannot be allowed");
        let plain = Editor::new(rule("b", 0, &[]), context(25, false), false);
        assert!(!plain.detail().show_handoff, "nothing is offered without an agent");
    }

    #[test]
    fn a_field_of_another_type_gets_a_fitting_operator() {
        let _language = test_language(Language::English);
        let mut row = Row::new(&condition(RuleField::Subject, RuleOperator::Contains, "abc"));
        assert_eq!(row.error, None);
        set_field(&mut row, RuleField::Recipient);
        assert_eq!(row.operator, (RuleOperator::Contains, false), "it still fits");
        set_field(&mut row, RuleField::SizeBytes);
        assert_eq!(row.operator, (RuleOperator::GreaterThan, false));
        assert_eq!(row.error.as_deref(), Some(tr("RuleValidation_NumberInvalid")));
        assert_eq!(row.item().unit, tr("RuleEditor_UnitBytes"));
        assert_eq!(row.item().operators.row_count(), 6);
        for (value, valid) in [(" 1048576 ", true), ("-1", false), ("1.5", false), ("", false), ("0", true)] {
            change(&mut row, |i| i.value = value.into());
            assert_eq!(row.error.is_none(), valid, "{value:?}");
        }
        change(&mut row, |i| i.match_case = true);
        assert!(!row.build().case_sensitive);
        set_field(&mut row, RuleField::HasAttachments);
        assert!(!row.item().has_value && row.error.is_none());
        assert_eq!(row.build().value, "");
        // The evaluator accepts every operator that is offered.
        for field in FIELDS {
            for (operator, negate) in operators_for(type_of(field)) {
                let condition = RuleCondition { negate, header_name: Some("X".into()), ..condition(field, operator, "1") };
                assert_eq!(Row::new(&condition).build().operator, operator);
                let probe = MailRule {
                    conditions: RuleConditionGroup { conditions: vec![condition], ..Default::default() },
                    ..rule("x", 0, &[])
                };
                assert!(validate_detailed(&probe, &Default::default()).is_empty(), "{field:?} {operator:?}");
            }
        }
    }

    #[test]
    fn broken_patterns_are_reported_without_their_text() {
        let _language = test_language(Language::English);
        let mut row = Row::new(&condition(RuleField::Subject, RuleOperator::Regex, "([a-z"));
        assert_eq!(row.error.as_deref(), Some(tr("RuleValidation_RegexInvalid")));
        assert!(row.note().contains("ms"));
        change(&mut row, |i| i.value = "[a-z]+".into());
        assert_eq!(row.error, None);
        change(&mut row, |i| i.value = "".into());
        assert_eq!(row.error.as_deref(), Some(tr("RuleValidation_ValueMissing")));
        set_operator(&mut row, (RuleOperator::Equals, false));
        assert_eq!(row.error, None, "means that the subject is empty");
        set_field(&mut row, RuleField::Header);
        set_operator(&mut row, (RuleOperator::Contains, true));
        change(&mut row, |i| i.value = "yes".into());
        assert_eq!(row.error.as_deref(), Some(tr("RuleValidation_HeaderNameMissing")));
        change(&mut row, |i| i.header = " List-Unsubscribe ".into());
        assert_eq!(row.error, None);
        let built = row.build();
        assert!(built.negate && built.header_name.as_deref() == Some("List-Unsubscribe"));
        let long = Row::new(&condition(RuleField::Subject, RuleOperator::Wildcard, &"x".repeat(1001)));
        assert_eq!(long.error, Some(trf("RuleValidation_PatternTooLong", &["1000"])));
    }

    #[test]
    fn an_imported_operator_that_is_not_offered_stays() {
        let mut row = Row::new(&RuleCondition { negate: true, ..condition(RuleField::IsRead, RuleOperator::IsTrue, "") });
        assert_eq!(row.item().operators.row_count(), 3);
        assert!(row.build().negate);
        set_operator(&mut row, (RuleOperator::IsFalse, false));
        assert!(!row.build().negate);
    }

    #[test]
    fn a_none_of_group_is_a_negated_any_group() {
        let mut editor = editor(rule("a", 0, &[]));
        editor.add_group();
        editor.edit_group(0, Combine::None as i32);
        editor.change_condition(Some(0), 0, |i| i.value = "a@example.com".into());
        editor.add_condition(Some(0));
        assert!(!editor.errors().is_empty());
        editor.change_condition(Some(0), 1, |i| i.value = "b@example.com".into());
        assert!(editor.errors().is_empty() && editor.is_dirty());
        let built = editor.build();
        let group = &built.conditions.groups[0];
        assert!(group.negate && group.mode == RuleGroupMode::Any && group.conditions.len() == 2);
        assert_eq!(built.conditions.conditions.len(), 1);
        assert_eq!(Editor::new(built, context(1, false), false).groups()[0].mode(), Combine::None as i32);
        editor.remove_condition(Some(0), 1);
        editor.remove_condition(Some(0), 0);
        assert_eq!(editor.errors(), said("RuleValidation_EmptyGroup"));
        editor.remove_group(0);
        assert!(editor.errors().is_empty());
        editor.remove_condition(None, 0);
        assert_eq!(editor.errors(), said("RuleValidation_NoConditions"));
    }

    #[test]
    fn renaming_keeps_the_fingerprint_and_undoing_is_clean() {
        let original = rule("Newsletters", 0, &[]);
        let mut editor = editor(original.clone());
        assert!(!editor.is_dirty());
        editor.change(|f| f.name = "Renamed ".into());
        assert!(editor.is_dirty());
        assert_eq!(editor.build().name, "Renamed");
        assert_eq!(fingerprint::compute_rule(&original), fingerprint::compute_rule(&editor.build()));
        editor.change(|f| f.name = original.name.as_str().into());
        assert!(!editor.is_dirty());
        editor.change(|f| f.flag = true);
        editor.add_condition(None);
        editor.revert();
        assert!(!editor.is_dirty() && !editor.fields().flag);
        assert_eq!(editor.build(), original);
        editor.change(|f| f.name = "x".repeat(300).into());
        assert_eq!(editor.build().name.len(), 200);
    }

    #[test]
    fn missing_parts_are_listed() {
        let _language = test_language(Language::English);
        let context = context(25, false);
        let mut editor = Editor::new(MailRule::new(Uuid::new_v4(), " "), context.clone(), true);
        editor.change(|f| f.selected_accounts = 1);
        let expected = ["NameEmpty", "NoAccountSelected", "ConditionErrors", "NoActions"];
        assert_eq!(editor.errors(), expected.map(|k| tr(&format!("RuleValidation_{k}")).to_owned()));
        editor.toggle_account(0, true);
        editor.change_condition(None, 0, |i| i.value = "x@example.com".into());
        editor.change(|f| (f.name, f.highlight, f.color) = ("Rule".into(), true, "red".into()));
        assert_eq!(editor.errors(), said("RuleValidation_ColorInvalid"));
        assert!(!editor.item().has_swatch);
        editor.change(|f| f.color = "#123abc".into());
        assert!(editor.errors().is_empty() && editor.item().has_swatch);
        let built = editor.build();
        assert_eq!(built.account_scope, [context.accounts[0].id]);
        assert_eq!(built.actions, [action(RuleActionKind::Highlight, Some("#123ABC".into()))]);
        editor.change(|f| (f.categorize, f.categories) = (true, " ; ".into()));
        assert_eq!(editor.errors(), said("RuleValidation_CategoryMissing"));
        editor.change(|f| f.categories = "News; ; Work;News".into());
        let categories: Vec<_> = editor.build().actions.into_iter().filter_map(|a| a.argument).collect();
        assert_eq!(categories, ["#123ABC", "News", "Work"]);
    }

    #[test]
    fn moving_mail_needs_an_authorization_for_exactly_this_action() {
        let _language = test_language(Language::English);
        let mut editor = Editor::new(rule("a", 0, &[]), context(7, true), false);
        assert!(!editor.detail().has_destructive);
        editor.choose_moving(Some(RuleActionKind::MoveToTrash));
        assert!(editor.detail().server_note);
        editor.change(|f| f.active = 1);
        let detail = editor.detail();
        assert!(detail.has_destructive && !detail.server_note);
        assert!(detail.warning.contains('7') && detail.warning.contains(tr("RuleEditor_DestructiveTrashNote")));
        assert_eq!(detail.authorization, tr("RuleEditor_Authorize_MoveToTrash"));
        assert!(editor.errors().is_empty());
        assert_eq!(editor.notices(), said("RuleNotice_NotAuthorized"));
        assert!(!editor.build().destructive_actions_authorized);
        assert!(!editor.item().destructive_warning);
        assert_eq!(editor.item().destructive, tr("Rules_Badge_DestructiveNotAuthorized"));

        editor.change(|f| f.authorized = true);
        assert!(editor.notices().is_empty() && editor.build().destructive_actions_authorized);
        assert!(editor.item().destructive_warning);

        editor.choose_moving(Some(RuleActionKind::ReportSpam));
        assert!(!editor.fields().authorized && !editor.build().destructive_actions_authorized);
        editor.change(|f| f.authorized = true);
        editor.change(|f| f.folder = "another folder".into());
        assert!(!editor.fields().authorized);
        editor.change(|f| f.authorized = true);
        editor.choose_moving(None);
        assert!(!editor.build().destructive_actions_authorized);
    }

    #[test]
    fn deleting_permanently_has_its_own_warning_and_authorization() {
        let _language = test_language(Language::English);
        let mut editor = Editor::new(rule("a", 0, &[]), context(7, true), false);
        editor.change(|f| f.active = 1);
        editor.choose_moving(Some(RuleActionKind::MoveToTrash));
        editor.change(|f| f.authorized = true);
        editor.choose_moving(Some(RuleActionKind::DeletePermanently));
        assert!(!editor.build().destructive_actions_authorized, "moving to Trash never allows deleting");
        assert_eq!(editor.new_risk(), None, "nothing happens without the authorization");
        let detail = editor.detail();
        assert_eq!(detail.warning_title, tr("RuleEditor_PermanentTitle"));
        assert_eq!(detail.warning, trf("RuleEditor_PermanentWarning", &["7"]));
        assert_eq!(editor.item().destructive, tr("Rules_Badge_PermanentNotAuthorized"));
        assert_eq!(detail.authorization, tr("RuleEditor_Authorize_DeletePermanently"));
        editor.change(|f| f.authorized = true);
        assert_eq!(editor.item().destructive, tr("Rules_Badge_Permanent"));
        assert!(editor.build().deletes_permanently());
        assert!(editor.new_risk().unwrap().contains(tr("Rules_RiskPermanent")));
    }

    #[test]
    fn a_wider_reach_needs_a_new_authorization_and_is_a_risk_only_when_it_moves_mail() {
        let _language = test_language(Language::English);
        let mut editor = editor(rule("a", 0, &[]));
        assert_eq!((editor.fields().reach, editor.detail().reach_help.as_str()), (0, tr("RuleEditor_ReachHelpNew")));
        editor.change(|f| (f.active, f.reach) = (1, 2));
        assert_eq!((editor.build().applies_to, editor.new_risk()), (RuleReach::All, None));
        assert_eq!(editor.detail().reach_help, tr("RuleEditor_ReachHelpWide"));
        editor.change(|f| f.reach = 0);
        editor.choose_moving(Some(RuleActionKind::MoveToTrash));
        editor.change(|f| f.authorized = true);
        assert_eq!(editor.new_risk(), None);
        editor.change(|f| f.reach = 1);
        assert!(!editor.fields().authorized && editor.detail().warning.contains(tr("RuleEditor_ReachWarning")));
        editor.change(|f| f.authorized = true);
        assert!(editor.new_risk().unwrap().contains(tr("RuleEditor_ReachWarning")));
        editor.change(|f| f.reach = 0);
        assert!(editor.fields().authorized, "a narrower reach stays allowed");
    }

    #[test]
    fn a_risk_that_is_stored_already_is_not_asked_again() {
        let _language = test_language(Language::English);
        let stored = MailRule {
            mode: RuleExecutionMode::Active,
            destructive_actions_authorized: true,
            applies_to: RuleReach::All,
            ..rule("a", 0, &[(RuleActionKind::DeletePermanently, None)])
        };
        let mut editor = editor(stored.clone());
        editor.change(|f| (f.name, f.flag) = ("other name".into(), true));
        assert_eq!(editor.new_risk(), None);
        editor.change_condition(None, 0, |c| c.value = "b".into());
        assert!(editor.new_risk().is_some(), "other messages are concerned");
        editor.revert();
        editor.set_enabled(false);
        assert_eq!(editor.new_risk(), None);
        let editor = self::editor(MailRule { is_enabled: false, ..stored });
        assert!(editor.risk_when_enabled().is_some());
    }

    #[test]
    fn the_tip_shows_everything_and_the_search_finds_it() {
        let _language = test_language(Language::English);
        let long = "x".repeat(200);
        let mut stored = rule("Invoices", 0, &[(RuleActionKind::MoveToTrash, None)]);
        stored.conditions.conditions[0].value = format!("{long} Faktura");
        let editor = editor(stored);
        let tip = editor.item().tip;
        assert!(tip.contains(&long) && tip.contains("Faktura\"\n→ Move to Trash"), "{tip}");
        for search in ["", "INVOICE", "faktura trash", "subject"] {
            assert!(editor.matches(search), "{search}");
        }
        assert!(!editor.matches("faktura spam"));
    }

    #[test]
    fn marking_for_deletion_is_local() {
        let mut editor = editor(rule("a", 0, &[(RuleActionKind::MarkForDeletion, None)]));
        assert!(editor.fields().mark_deletion && editor.moving().is_none());
        editor.change(|f| (f.mark_deletion, f.authorized) = (false, true));
        assert!(!editor.build().destructive_actions_authorized && editor.build().actions.is_empty());
    }

    #[test]
    fn reporting_spam_is_offered_when_an_account_supports_it_or_the_rule_uses_it() {
        let spam = &[(RuleActionKind::ReportSpam, None)];
        for (actions, supported, offered) in [(&[][..], false, 4), (&[], true, 5), (spam, false, 5)] {
            assert_eq!(Editor::new(rule("a", 0, actions), context(1, supported), false).destructive_names().len(), offered);
        }
    }

    #[test]
    fn a_target_folder_is_required_and_offered_for_one_account() {
        let _language = test_language(Language::English);
        let mut editor = editor(rule("a", 0, &[]));
        editor.choose_moving(Some(RuleActionKind::MoveToFolder));
        assert_eq!(editor.errors(), said("RuleValidation_FolderMissing"));
        assert_eq!(editor.folder_account(), None);
        assert_eq!(editor.detail().folder_status, tr("RuleEditor_FoldersNeedOneAccount"));
        editor.change(|f| f.selected_accounts = 1);
        editor.toggle_account(1, true);
        assert_eq!(editor.folder_account().unwrap().display_name, "Work");
        let folder =
            |id: &str, kind| MailFolder { id: id.into(), display_name: format!("Folder {id}"), kind, ..Default::default() };
        editor.set_folders(Some(vec![folder("2", FolderKind::Folder), folder("1", FolderKind::Folder)]));
        assert_eq!(editor.folder_names(), ["Folder 1", "Folder 2"]);
        editor.pick_folder(1);
        assert!(editor.errors().is_empty());
        assert_eq!(editor.build().actions.last().unwrap().argument.as_deref(), Some("2"));
        editor.set_folders(None);
        assert_eq!(editor.detail().folder_status, tr("RuleEditor_FoldersFailed"));
    }

    #[test]
    fn an_unknown_sound_stays_until_another_is_chosen() {
        let mut editor = editor(rule("a", 0, &[(RuleActionKind::PlaySound, Some("chime"))]));
        let sound = |editor: &Editor| editor.build().actions[0].argument.clone();
        assert_eq!(sound_names().len(), 6);
        assert_eq!(editor.fields().sound, 1, "it is played as the standard sound");
        editor.change(|f| f.flag = true);
        assert_eq!(sound(&editor).as_deref(), Some("chime"));
        editor.change(|f| f.sound = 3);
        assert_eq!(sound(&editor).as_deref(), Some("reminder"));
        editor.change(|f| f.sound = 0);
        assert_eq!(sound(&editor), None);
    }

    #[test]
    fn removed_accounts_stay_so_that_the_rule_never_widens() {
        let removed = AccountId::new_random();
        let editor = editor(MailRule { account_scope: vec![removed], ..rule("a", 0, &[]) });
        assert_eq!(editor.fields().selected_accounts, 1);
        assert!(!editor.detail().unknown_accounts.is_empty() && editor.errors().is_empty() && !editor.is_dirty());
        assert_eq!(editor.build().account_scope, [removed]);
    }

    #[test]
    fn conditions_that_cannot_be_shown_are_kept() {
        let leaf = |count| RuleConditionGroup {
            conditions: vec![condition(RuleField::Subject, RuleOperator::Contains, "x"); count],
            ..Default::default()
        };
        let nest = |group| RuleConditionGroup { groups: vec![group], ..Default::default() };
        let not_all = RuleConditionGroup { negate: true, ..leaf(1) };
        for conditions in [nest(nest(leaf(1))), nest(not_all.clone()), not_all, leaf(MAX_ROWS + 1)] {
            let mut editor = editor(MailRule { conditions: conditions.clone(), ..rule("a", 0, &[]) });
            assert!(editor.detail().complex && !editor.detail().complex_text.is_empty());
            editor.change(|f| f.name = "Changed".into());
            assert_eq!(editor.build().conditions, conditions);
            editor.replace_conditions();
            assert!(!editor.detail().complex);
            assert_eq!(editor.build().conditions.conditions.len(), 1);
            editor.revert();
            assert!(editor.detail().complex && !editor.is_dirty());
        }
    }

    #[test]
    fn the_list_shows_server_actions_first_and_no_colour_code() {
        let _language = test_language(Language::English);
        let actions = [
            (RuleActionKind::Highlight, Some("#C62828")),
            (RuleActionKind::AssignCategory, Some("Suspicious")),
            (RuleActionKind::MoveToTrash, None),
        ];
        assert_eq!(editor(rule("a", 0, &actions)).item().caption, "Move to Trash, Highlight, Category \"Suspicious\"");
    }

    #[test]
    fn edits_made_while_saving_stay_unsaved() {
        let mut editor = Editor::new(rule("a", 0, &[]), context(1, false), true);
        let written = editor.build();
        editor.change(|f| f.flag = true);
        editor.mark_saved(&written, MailRule { order: 4, ..written.clone() });
        assert!(!editor.is_new() && editor.is_dirty() && editor.fields().flag);
        let written = editor.build();
        editor.mark_saved(&written, written.clone());
        assert!(!editor.is_dirty());
        assert_eq!(editor.build().order, 4);
    }
}
