//! What the rules would do with messages that the user selected, and the question about it.

use crate::{
    rules_text as text,
    strings::{tr, trf},
};
use mailmonitor_application::rules::{RuleRunRequest, RuleSimulationResult, to_operation_kind};
use mailmonitor_core::{
    accounts::AccountId,
    agents::MAX_PER_TARGET_AND_HOUR,
    messages::MessageKey,
    providers::MessageOperationKind,
    rules::{MailRule, RuleActionKind, RuleEvaluationWarning, RuleWarningKind},
};
use std::collections::{BTreeMap, HashMap, HashSet};
use uuid::Uuid;

/// The messages by account, in parts that one run accepts.
pub fn requests(keys: &[MessageKey]) -> Vec<(AccountId, Vec<MessageKey>)> {
    let mut accounts: Vec<(AccountId, Vec<MessageKey>)> = vec![];
    for key in keys {
        match accounts.iter_mut().rev().find(|a| a.0 == key.account_id) {
            Some((_, messages)) if messages.len() < RuleRunRequest::MAX_MESSAGES => messages.push(key.clone()),
            _ => accounts.push((key.account_id, vec![key.clone()])),
        }
    }
    accounts
}

/// The actions on the server, counted for the question.
#[derive(Default)]
pub struct Plan {
    /// Exactly what the user is asked about; the run leaves out everything else.
    pub confirmed: HashSet<(MessageKey, RuleActionKind)>,
    /// The messages that are handed over to the agents of these rules.
    pub handoffs: HashSet<(MessageKey, Uuid)>,
    /// Messages for each agent, by its name.
    agents: BTreeMap<String, usize>,
    over_agent_cap: usize,
    /// A rule would hand messages over, but it may not.
    agent_refused: bool,
    /// Most messages per account that are moved or deleted at once.
    cap: usize,
    per_account: HashMap<AccountId, usize>,
    over_cap: usize,
    /// How often each action is done, in the order of the kinds.
    counts: BTreeMap<u8, (RuleActionKind, usize)>,
    refused: BTreeMap<String, usize>,
    /// Messages that only rules in simulation or without authorization would change.
    simulated: usize,
    /// Messages that are not moved or deleted because a rule above could not be evaluated.
    held_back: usize,
    warnings: Vec<RuleEvaluationWarning>,
}

impl Plan {
    pub fn new(cap: usize) -> Self {
        Self { cap, ..Default::default() }
    }

    /// Some messages were evaluated without their text, so the counts may be too low.
    pub fn note_missing_texts(&mut self, warnings: &[RuleEvaluationWarning]) {
        self.warnings.extend(warnings.iter().filter(|w| w.kind == RuleWarningKind::BodyUnavailable).cloned());
    }

    /// Adds the evaluated messages of one account. `available` says why an operation is not possible there.
    pub fn add(&mut self, result: &RuleSimulationResult, available: impl Fn(MessageOperationKind) -> Result<(), String>) {
        self.warnings.extend(result.warnings.iter().cloned());
        for item in &result.matches {
            let (mut only_simulated, mut held_back) = (false, false);
            for matched in &item.result.matches {
                let wanted = matched.rule.actions.iter().filter(|a| a.kind.is_executed_per_message());
                only_simulated |= wanted
                    .clone()
                    .any(|a| matched.is_simulation || (a.kind.is_destructive() && !matched.rule.destructive_actions_authorized));
                if matched.is_simulation {
                    continue;
                }
                for kind in matched.actions.iter().map(|a| a.kind).filter(|k| k.is_executed_per_message()) {
                    if let Some(Err(reason)) = to_operation_kind(kind).map(&available) {
                        *self.refused.entry(reason).or_default() += 1;
                        continue;
                    }
                    if kind.is_destructive() {
                        if item.held_back_below.is_some_and(|guard| guard < (matched.rule.order, matched.rule.id)) {
                            held_back = true;
                            continue;
                        }
                        let count = self.per_account.entry(item.key.account_id).or_default();
                        if *count >= self.cap {
                            self.over_cap += 1;
                            continue;
                        }
                        *count += 1;
                    }
                    self.confirmed.insert((item.key.clone(), kind));
                    self.counts.entry(kind as u8).or_insert((kind, 0)).1 += 1;
                }
            }
            self.simulated += usize::from(only_simulated);
            self.held_back += usize::from(held_back);
        }
    }

    /// Adds what the rules hand over to agents. `target` names the agent or says why nothing may be handed over.
    pub fn add_handoffs(&mut self, result: &RuleSimulationResult, target: impl Fn(&MailRule) -> Result<String, String>) {
        for item in &result.matches {
            for rule in item.result.matches.iter().map(|m| &m.rule).filter(|r| r.agent_handoff.is_some()) {
                match target(rule) {
                    Err(reason) => {
                        self.agent_refused = true;
                        *self.refused.entry(trf("ApplyRules_HandoffRefused", &[&reason])).or_default() += 1;
                    }
                    // More would only wait for the limit of the next hours.
                    Ok(_) if self.handoffs.len() >= MAX_PER_TARGET_AND_HOUR => self.over_agent_cap += 1,
                    Ok(name) => {
                        self.handoffs.insert((item.key.clone(), rule.id));
                        *self.agents.entry(name).or_default() += 1;
                    }
                }
            }
        }
    }

    /// The messages that would be moved or deleted.
    pub fn leaving(&self) -> HashSet<MessageKey> {
        self.confirmed.iter().filter(|c| c.1.is_destructive()).map(|c| c.0.clone()).collect()
    }

    /// The user is asked when messages leave their folder or this computer, and learns why an agent gets nothing.
    pub fn needs_question(&self) -> bool {
        self.agent_refused || !self.handoffs.is_empty() || self.confirmed.iter().any(|c| c.1.is_destructive())
    }

    /// Nothing would be done.
    pub fn is_empty(&self) -> bool {
        self.counts.is_empty() && self.handoffs.is_empty()
    }

    pub fn question(&self) -> String {
        let on_server = self.counts.values().map(|(kind, count)| (text::action(*kind).to_owned(), count));
        let to_agents = self.agents.iter().map(|(name, count)| (trf("RuleAction_HandoffFormat", &[name]), count));
        let actions: Vec<_> = on_server.chain(to_agents).map(|(action, count)| format!("• {action}: {count}")).collect();
        let mut parts = vec![format!("{}\n{}", tr("ApplyRules_Confirm"), actions.join("\n"))];
        if self.confirmed.iter().any(|c| c.1 == RuleActionKind::DeletePermanently) {
            parts.push(tr("ApplyRules_Permanent").into());
        }
        if !self.handoffs.is_empty() {
            parts.push(tr("ApplyRules_Handoff").into());
        }
        parts.extend(self.notes());
        parts.join("\n\n")
    }

    /// Why nothing happens.
    pub fn nothing(&self) -> String {
        [tr("ApplyRules_Nothing").to_owned()].into_iter().chain(self.notes()).collect::<Vec<_>>().join("\n\n")
    }

    fn notes(&self) -> Vec<String> {
        let mut notes = vec![];
        if self.over_cap > 0 {
            notes.push(trf("ApplyRules_Limit", &[&self.cap.to_string(), &self.over_cap.to_string()]));
        }
        if self.over_agent_cap > 0 {
            let (cap, more) = (MAX_PER_TARGET_AND_HOUR.to_string(), self.over_agent_cap.to_string());
            notes.push(trf("ApplyRules_HandoffLimit", &[&cap, &more]));
        }
        if self.held_back > 0 {
            notes.push(trf("ApplyRules_HeldBack", &[&self.held_back.to_string()]));
        }
        notes.extend(self.refused.iter().map(|(reason, count)| trf("ApplyRules_Refused", &[&count.to_string(), reason])));
        if self.simulated > 0 {
            notes.push(trf("ApplyRules_Simulation", &[&self.simulated.to_string()]));
        }
        if !self.warnings.is_empty() {
            notes.push(trf("RuleTest_Warnings", &[&text::warning_summary(&self.warnings)]));
        }
        notes
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        rules_editor::testing::rule,
        strings::{Language, test_language},
    };
    use mailmonitor_application::rules::RuleSimulationItem;
    use mailmonitor_core::rules::{MailRule, RuleEvaluationResult, RuleExecutionMode, RuleMatch};
    use std::sync::Arc;

    fn matched(kind: RuleActionKind, active: bool) -> RuleMatch {
        let mode = if active { RuleExecutionMode::Active } else { RuleExecutionMode::Simulation };
        let rule = MailRule { mode, destructive_actions_authorized: true, ..rule("a", 0, &[(kind, None)]) };
        RuleMatch { actions: rule.actions.clone(), rule: Arc::new(rule), is_simulation: !active }
    }
    fn result(matches: Vec<(MessageKey, RuleMatch)>) -> RuleSimulationResult {
        let item = |(key, matched)| RuleSimulationItem {
            key,
            subject: "x".into(),
            result: RuleEvaluationResult { matches: vec![matched], ..Default::default() },
            held_back_below: None,
        };
        RuleSimulationResult {
            messages_evaluated: matches.len(),
            matches: matches.into_iter().map(item).collect(),
            warnings: vec![],
        }
    }
    fn keys(account: AccountId, count: usize) -> Vec<MessageKey> {
        (0..count).map(|i| MessageKey::new(account, i.to_string())).collect()
    }

    #[test]
    fn the_question_names_every_action_and_warns_about_permanent_deletion() {
        let _language = test_language(Language::English);
        let (trash, permanent) = (RuleActionKind::MoveToTrash, RuleActionKind::DeletePermanently);
        let k = keys(AccountId::new_random(), 4);
        let mut plan = Plan::new(10);
        plan.add(
            &result(vec![(k[0].clone(), matched(trash, true)), (k[1].clone(), matched(RuleActionKind::Flag, true))]),
            |_| Ok(()),
        );
        assert!(!plan.question().contains(tr("ApplyRules_Permanent")));
        plan.add(&result(vec![(k[2].clone(), matched(permanent, true)), (k[3].clone(), matched(permanent, false))]), |_| Ok(()));
        let question = plan.question();
        for part in
            ["Move to Trash: 1", "Delete permanently: 1", tr("ApplyRules_Permanent"), &trf("ApplyRules_Simulation", &["1"])]
        {
            assert!(question.contains(part), "{part}: {question}");
        }
        let flag = (k[1].clone(), RuleActionKind::Flag);
        assert_eq!(plan.confirmed, HashSet::from([(k[0].clone(), trash), flag, (k[2].clone(), permanent)]));
        assert_eq!(plan.leaving(), HashSet::from([k[0].clone(), k[2].clone()]));
    }

    #[test]
    fn handing_over_is_named_limited_and_refused_with_the_reason() {
        let _language = test_language(Language::English);
        let handing = |agent: bool| {
            let mut matched = matched(RuleActionKind::Highlight, true);
            let handoff = agent.then(|| mailmonitor_core::agents::RuleHandoff::new(Uuid::new_v4()));
            matched.rule = Arc::new(MailRule { agent_handoff: handoff, ..(*matched.rule).clone() });
            matched
        };
        let k = keys(AccountId::new_random(), MAX_PER_TARGET_AND_HOUR + 1);
        let all = result(k.iter().map(|k| (k.clone(), handing(true))).collect());
        let mut plan = Plan::new(5);
        plan.add_handoffs(&result(vec![(k[0].clone(), handing(false))]), |_| Ok("Dot".into()));
        assert!(plan.is_empty());
        plan.add_handoffs(&all, |_| Ok("Dot".into()));
        assert!(!plan.is_empty() && plan.leaving().is_empty());
        assert_eq!(plan.handoffs.len(), MAX_PER_TARGET_AND_HOUR);
        let question = plan.question();
        for part in ["Hand over to: Dot: 30", tr("ApplyRules_Handoff"), &trf("ApplyRules_HandoffLimit", &["30", "1"])] {
            assert!(question.contains(part), "{part}: {question}");
        }

        let mut plan = Plan::new(5);
        plan.add_handoffs(&all, |_| Err("not allowed".into()));
        assert!(plan.is_empty() && plan.nothing().contains("not allowed"));
        // Another action of the rule must not hide that.
        plan.add(&result(vec![(k[0].clone(), matched(RuleActionKind::Flag, true))]), |_| Ok(()));
        assert!(plan.needs_question() && plan.question().contains("not allowed"));
        let mut plan = Plan::new(5);
        plan.add(&result(vec![(k[0].clone(), matched(RuleActionKind::Flag, true))]), |_| Ok(()));
        assert!(!plan.needs_question());
    }

    #[test]
    fn what_a_rule_above_may_protect_is_not_counted() {
        let _language = test_language(Language::English);
        let k = keys(AccountId::new_random(), 1);
        let mut dry = result(vec![(k[0].clone(), matched(RuleActionKind::MoveToTrash, true))]);
        for (order, held_back) in [(-1, true), (1, false)] {
            dry.matches[0].held_back_below = Some((order, uuid::Uuid::nil()));
            let mut plan = Plan::new(5);
            plan.add(&dry, |_| Ok(()));
            assert_eq!(plan.is_empty(), held_back);
            assert_eq!(plan.nothing().contains(&trf("ApplyRules_HeldBack", &["1"])), held_back);
        }
    }

    #[test]
    fn missing_texts_are_mentioned() {
        let _language = test_language(Language::English);
        let warning =
            |kind| RuleEvaluationWarning { rule_id: uuid::Uuid::nil(), rule_name: "a".into(), kind, message: "m".into() };
        let warnings = [warning(RuleWarningKind::BodyUnavailable), warning(RuleWarningKind::RegexTimeout)];
        let mut plan = Plan::new(5);
        plan.note_missing_texts(&warnings);
        let expected = trf("RuleTest_Warnings", &[&text::warning_summary(&warnings[..1])]);
        assert!(plan.nothing().contains(&expected));
    }

    #[test]
    fn the_maximum_holds_for_each_account() {
        let _language = test_language(Language::English);
        let mut plan = Plan::new(2);
        for count in [3, 1] {
            let all = keys(AccountId::new_random(), count);
            plan.add(&result(all.into_iter().map(|k| (k, matched(RuleActionKind::MoveToTrash, true))).collect()), |_| Ok(()));
        }
        assert_eq!(plan.confirmed.len(), 3);
        assert!(plan.question().contains(&trf("ApplyRules_Limit", &["2", "1"])));
    }

    #[test]
    fn what_is_refused_or_only_simulated_leaves_nothing_to_do() {
        let _language = test_language(Language::English);
        let k = keys(AccountId::new_random(), 2);
        let mut plan = Plan::new(5);
        let matches = vec![
            (k[0].clone(), matched(RuleActionKind::MoveToTrash, true)),
            (k[1].clone(), matched(RuleActionKind::MoveToTrash, false)),
        ];
        plan.add(&result(matches), |_| Err("read only".into()));
        assert!(plan.is_empty() && plan.confirmed.is_empty());
        let text = plan.nothing();
        assert!(text.contains("read only") && text.contains(&trf("ApplyRules_Simulation", &["1"])), "{text}");
    }

    #[test]
    fn messages_are_split_by_account_and_size() {
        let (a, b) = (AccountId::new_random(), AccountId::new_random());
        let mut all = keys(a, RuleRunRequest::MAX_MESSAGES + 1);
        all.insert(1, MessageKey::new(b, "1"));
        let sizes: Vec<_> = requests(&all).into_iter().map(|(id, messages)| (id, messages.len())).collect();
        assert_eq!(sizes, [(a, RuleRunRequest::MAX_MESSAGES), (b, 1), (a, 1)]);
    }
}
