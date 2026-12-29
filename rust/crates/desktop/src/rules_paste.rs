//! Conversion of pasted PopMan rules with a preview. The text is untrusted; every rule is added in simulation mode and
//! without the authorization to move mail.

use crate::{
    account_form::update_model,
    rules_text as text,
    strings::{tr, trf},
    ui::{self, PastedRule, PopManRulePasteWindow},
    windows::{ShowOptions, WindowKind, Windows},
};
use mailmonitor_core::{
    accounts::AccountSettings,
    import::{ImportItemStatus, ImportNoticeSeverity, ImportedRuleDraft},
    rules::{
        MailRule,
        transfer::{PopManRuleConversion, RuleTextConverter},
    },
};
use mailmonitor_security::text::clean_single_line;
use mailmonitor_setup::import::{MAX_RULE_TEXT_LENGTH, PopManRuleTextConverter};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::RefCell, rc::Rc, sync::Arc};

ui::app_windows!(PopManRulePasteWindow);

struct Item {
    rule: MailRule,
    shown: PastedRule,
}

impl Item {
    fn new(draft: ImportedRuleDraft) -> Self {
        let mut rule = draft.rule.as_imported_safe();
        if let Some(name) = localize_default_name(&rule.name) {
            rule.name = name;
        }
        let name = clean_single_line(&rule.name, 200);
        let notices: Vec<_> = draft.notices.iter().map(text::import_notice).collect();
        let needs_review = draft.status == ImportItemStatus::NeedsReview
            || draft.notices.iter().any(|n| n.severity >= ImportNoticeSeverity::Warning);
        let shown = PastedRule {
            name: if name.is_empty() { tr("Rules_Unnamed").into() } else { name.into() },
            line: draft.line.filter(|l| *l > 0).map(|l| trf("PopManPaste_Line", &[&l.to_string()])).unwrap_or_default().into(),
            conditions: text::conditions(&rule.conditions, 300).into(),
            actions: text::actions(&rule.actions).into(),
            notices: notices.join("\n").into(),
            warning: needs_review,
            destructive: rule.has_destructive_actions(),
            selected: draft.is_selected_by_default() && rule.is_enabled,
        };
        Self { rule, shown }
    }
}

/// The converter names a rule without a name "Rule #N"; returns the translated form of exactly such a name.
fn localize_default_name(name: &str) -> Option<String> {
    let number = name.strip_prefix("Rule #")?;
    let valid = (1..=9).contains(&number.len()) && number.bytes().all(|b| b.is_ascii_digit());
    valid.then(|| trf("PopManPaste_DefaultRuleName", &[number]))
}

#[derive(Default)]
struct State {
    items: Vec<Item>,
    unsupported: Vec<String>,
    notices: Vec<String>,
    summary: (String, bool),
    busy: bool,
}

struct PasteModel {
    converter: Arc<dyn RuleTextConverter>,
    accounts: Arc<Vec<AccountSettings>>,
    state: RefCell<State>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

impl PasteModel {
    fn new(converter: Arc<dyn RuleTextConverter>, accounts: Vec<AccountSettings>) -> Rc<Self> {
        Rc::new(Self { converter, accounts: Arc::new(accounts), state: RefCell::default(), changed: RefCell::default() })
    }

    fn notify(&self) {
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    async fn convert(&self, source: String) {
        if source.trim().is_empty() || self.state.borrow().busy {
            return;
        }
        *self.state.borrow_mut() = State { busy: true, ..Default::default() };
        self.notify();
        let state = if source.len() > MAX_RULE_TEXT_LENGTH {
            State { summary: (tr("PopManPaste_TooLong").into(), true), ..Default::default() }
        } else {
            let (converter, accounts) = (self.converter.clone(), self.accounts.clone());
            match tokio::task::spawn_blocking(move || converter.convert_popman_rules(&source, &accounts)).await {
                Ok(conversion) => Self::describe(conversion),
                Err(_) => {
                    tracing::warn!("Pasted rules could not be converted");
                    State { summary: (tr("PopManPaste_Failed").into(), true), ..Default::default() }
                }
            }
        };
        *self.state.borrow_mut() = state;
        self.notify();
    }

    fn describe(conversion: PopManRuleConversion) -> State {
        let items: Vec<_> = conversion.rules.into_iter().map(Item::new).collect();
        let unsupported: Vec<_> = conversion
            .unsupported
            .iter()
            .map(|item| {
                let name = localize_default_name(&item.name).unwrap_or_else(|| clean_single_line(&item.name, 100));
                let reason = text::import_notice(&item.reason);
                if name.is_empty() { reason } else { trf("PopManPaste_UnsupportedItem", &[&name, &reason]) }
            })
            .collect();
        let summary = if items.is_empty() {
            tr("PopManPaste_NoRules").into()
        } else {
            trf("PopManPaste_Summary", &[&items.len().to_string(), &unsupported.len().to_string()])
        };
        State {
            summary: (summary, items.is_empty()),
            notices: conversion.notices.iter().map(text::import_notice).collect(),
            items,
            unsupported,
            busy: false,
        }
    }

    fn select(&self, index: usize, selected: bool) {
        if let Some(item) = self.state.borrow_mut().items.get_mut(index) {
            item.shown.selected = selected;
        }
        self.notify();
    }

    fn selected(&self) -> Vec<MailRule> {
        self.state.borrow().items.iter().filter(|i| i.shown.selected).map(|i| i.rule.clone()).collect()
    }
}

fn strings(texts: &[String]) -> Vec<SharedString> {
    texts.iter().map(SharedString::from).collect()
}

fn create_window(model: &Rc<PasteModel>) -> Result<PopManRulePasteWindow, slint::PlatformError> {
    let window = PopManRulePasteWindow::new()?;
    let rules: Rc<VecModel<PastedRule>> = Rc::default();
    window.set_rules(ModelRc::from(rules.clone()));

    let (weak_model, weak, list) = (Rc::downgrade(model), window.as_weak(), rules.clone());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) else { return };
        let state = model.state.borrow();
        update_model(&list, state.items.iter().map(|i| i.shown.clone()).collect());
        window.set_unsupported(ui::model(strings(&state.unsupported)));
        window.set_notices(ui::model(strings(&state.notices)));
        window.set_summary(state.summary.0.as_str().into());
        window.set_summary_error(state.summary.1);
        window.set_can_convert(!state.busy && !window.get_text().trim().is_empty());
        window.set_can_add(state.items.iter().any(|i| i.shown.selected));
    }));
    let edited = model.clone();
    window.on_edited(move || edited.notify());
    let (converting, weak) = (model.clone(), window.as_weak());
    window.on_convert(move || {
        let Some(source) = weak.upgrade().map(|w| w.get_text().to_string()) else { return };
        let model = converting.clone();
        ui::spawn(async move { model.convert(source).await });
    });
    let selecting = model.clone();
    window.on_toggled(move |index| {
        if let Some(rule) = rules.row_data(index as usize) {
            selecting.select(index as usize, rule.selected);
        }
    });
    Ok(window)
}

/// Shows the window and returns the rules that the user chose to add; empty when cancelled.
pub async fn show(windows: &Rc<Windows>, accounts: Vec<AccountSettings>) -> Vec<MailRule> {
    let model = PasteModel::new(Arc::new(PopManRuleTextConverter), accounts);
    let window = match create_window(&model) {
        Ok(window) => window,
        Err(error) => {
            tracing::error!(%error, "The window for pasted rules could not be created");
            return vec![];
        }
    };

    let id = windows.show(&window, ShowOptions { kind: Some(WindowKind::PopManRulePaste), modal: true, ..Default::default() });
    let result: Rc<RefCell<Vec<MailRule>>> = Rc::default();
    let (closing, adding, chosen) = (Rc::downgrade(windows), model.clone(), result.clone());
    window.on_add(move || {
        *chosen.borrow_mut() = adding.selected();
        if let Some(windows) = closing.upgrade() {
            windows.close(id);
        }
    });
    let closing = Rc::downgrade(windows);
    window.on_done(move || {
        if let Some(windows) = closing.upgrade() {
            windows.close(id);
        }
    });
    drop(window);
    windows.closed(id).await;
    result.take()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use mailmonitor_core::{
        accounts::{AccountId, MailProtocol},
        rules::{RuleActionKind, RuleExecutionMode},
    };

    const PASTED: &str = "define list Shops = {\"obchod.test\", \"shop.example.com\"}\r\n\r\n\
        From contains any of Shops -> Color(#2E7D32), NotNew\r\n\r\n\
        Subject contains \"Invoice\" -> Color(#F9A825), PrependSubject(\"[Invoice] \")\r\n\r\n\
        Subject contains \"Neobvyklé přihlášení\" -> Delete\r\n\r\n\
        Subject contains \"print me\" -> Print\r\n";

    fn model() -> Rc<PasteModel> {
        let account = AccountSettings::new(AccountId::new_random(), "Personal", MailProtocol::Imap);
        PasteModel::new(Arc::new(PopManRuleTextConverter), vec![account])
    }

    #[tokio::test]
    async fn pasted_rules_are_previewed_in_simulation() {
        let _language = test_language(Language::English);
        let model = model();
        model.convert(PASTED.into()).await;
        let state = model.state.borrow();
        assert!(state.items.len() >= 3 && !state.summary.1);
        for item in &state.items {
            assert_eq!(item.rule.mode, RuleExecutionMode::Simulation);
            assert!(!item.rule.destructive_actions_authorized && !item.shown.line.is_empty());
        }
        let has = |kind| state.items.iter().any(|i| i.rule.actions.iter().any(|a| a.kind == kind));
        assert!(has(RuleActionKind::SuppressNotification) && has(RuleActionKind::AssignCategory));
        let moving: Vec<_> = state.items.iter().filter(|i| i.shown.destructive).collect();
        assert_eq!(moving.len(), 1);
        assert!(moving[0].shown.actions.contains(tr("RuleAction_MoveToTrash")));
        // "Print" would start a program: it is only mentioned.
        assert!(!state.unsupported.is_empty() || state.items.iter().any(|i| !i.shown.notices.is_empty()));
        assert_eq!(
            state.summary.0,
            trf("PopManPaste_Summary", &[&state.items.len().to_string(), &state.unsupported.len().to_string()])
        );
    }

    #[tokio::test]
    async fn only_the_selected_rules_are_added() {
        let model = model();
        model.convert(PASTED.into()).await;
        let count = model.state.borrow().items.len();
        (0..count).for_each(|i| model.select(i, false));
        assert!(model.selected().is_empty());
        model.select(1, true);
        assert_eq!(model.selected(), [model.state.borrow().items[1].rule.clone()]);
    }

    #[tokio::test]
    async fn problems_with_the_text_are_told() {
        struct Broken;
        impl RuleTextConverter for Broken {
            fn convert_popman_rules(&self, _: &str, _: &[AccountSettings]) -> PopManRuleConversion {
                panic!("secret text")
            }
        }
        let _language = test_language(Language::English);
        let summary = |model: &PasteModel| model.state.borrow().summary.clone();
        let no_rules = model();
        no_rules.convert("this is not a rule".into()).await;
        assert_eq!(summary(&no_rules), (tr("PopManPaste_NoRules").into(), true));
        let broken = PasteModel::new(Arc::new(Broken), vec![]);
        broken.convert("x".into()).await;
        assert_eq!(summary(&broken), (tr("PopManPaste_Failed").into(), true));
        // Refused before the converter sees it.
        broken.convert("a".repeat(MAX_RULE_TEXT_LENGTH + 1)).await;
        assert_eq!(summary(&broken), (tr("PopManPaste_TooLong").into(), true));
    }

    #[tokio::test]
    async fn only_names_made_up_by_the_converter_are_translated() {
        let _language = test_language(Language::Czech);
        let model = model();
        model
            .convert(
                "Subject contains \"a\" -> Color(#2E7D32)\n\n[Name=\"Rule #7 custom\"] Subject contains \"b\" -> NotNew\n".into(),
            )
            .await;
        let names: Vec<_> = model.state.borrow().items.iter().map(|i| i.rule.name.clone()).collect();
        assert_eq!(names, [trf("PopManPaste_DefaultRuleName", &["1"]), "Rule #7 custom".into()]);
        for (name, expected) in [("Rule #12", true), ("Rule #", false), ("Rule #1a", false), ("My rule", false)] {
            assert_eq!(localize_default_name(name).is_some(), expected, "{name}");
        }
    }
    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let model = model();
            let window = create_window(&model).unwrap();
            let take = |name: &str, width, height| crate::shots::take(&window, &format!("paste-{name}-{suffix}"), width, height);
            take("empty", 980, 680);
            window.set_text(PASTED.into());
            model.convert(PASTED.into()).await;
            take("converted", 980, 680);
            window.hide().unwrap();
        }
    }
}
