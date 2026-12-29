//! Demo accounts of the built-in mock provider (no network, no credentials) and example rules for them.

use crate::strings::tr;
use mailmonitor_application::{ApplicationResult, accounts::AccountService};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol, palette},
    rules::{MailRule, RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleExecutionMode, RuleField, RuleGroupMode, RuleOperator},
};
use std::time::Duration;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

const DEFAULT: &str = "mock-default";
const FLAKY: &str = "mock-flaky";
const LARGE: &str = "mock-large";

fn account(name: &str, preset: &str, access_mode: AccessMode, color: &str) -> AccountSettings {
    AccountSettings {
        preset_id: Some(preset.into()),
        access_mode,
        color: Some(color.into()),
        poll_interval: Duration::from_secs(120).into(),
        ..AccountSettings::new(AccountId::new_random(), name, MailProtocol::Mock)
    }
}

/// Adds three demo accounts when there is no account; returns how many were added.
pub async fn seed_accounts(accounts: &AccountService) -> ApplicationResult<usize> {
    if !accounts.get_accounts().await?.is_empty() {
        return Ok(0);
    }
    let demo =
        [("Demo_Personal", DEFAULT, AccessMode::Manage), ("Demo_Work", FLAKY, AccessMode::Manage), ("Demo_Large", LARGE, AccessMode::ReadOnly)];
    let mut used: Vec<&str> = vec![];
    for (name, preset, mode) in demo {
        let color = palette::next_color(used.iter().map(|c| Some(*c)));
        used.push(color);
        accounts.add(account(tr(name), preset, mode, color), &CancellationToken::new()).await?;
    }
    Ok(demo.len())
}

/// Adds one more demo account with the first colour that no account uses.
pub async fn add_account(accounts: &AccountService) -> ApplicationResult<AccountSettings> {
    let existing = accounts.get_accounts().await?;
    let color = palette::next_color(existing.iter().map(|a| a.color.as_deref()));
    accounts.add(account(tr("Demo_NewAccountName"), DEFAULT, AccessMode::Manage, color), &CancellationToken::new()).await
}

/// Example rules for freshly created demo accounts; they match the synthetic senders of the mock provider.
pub fn rules() -> Vec<MailRule> {
    fn rule(number: u8, order: i32, name: &str, mode: RuleExecutionMode, conditions: &[(RuleField, RuleOperator, &str)]) -> MailRule {
        // Well-known ids, the same as in the .NET version.
        let id = Uuid::from_u128(0x6d3f1f0e_2b7a_4c1e_9a51_0c4d2e7b9a00 + u128::from(number));
        let condition = |&(field, operator, value): &(RuleField, RuleOperator, &str)| RuleCondition {
            field,
            operator,
            value: value.into(),
            header_name: None,
            case_sensitive: false,
            negate: false,
        };
        let conditions =
            RuleConditionGroup { mode: RuleGroupMode::Any, conditions: conditions.iter().map(condition).collect(), ..Default::default() };
        MailRule { order, mode, conditions, ..MailRule::new(id, tr(name)) }
    }
    let action = |kind, argument: Option<&str>| RuleAction { kind, argument: argument.map(str::to_owned) };
    use RuleActionKind::{AssignCategory, Highlight, MoveToTrash, SuppressNotification};
    vec![
        // Would go to Trash, but only in simulation: the history shows "would move to Trash, not authorized".
        MailRule {
            actions: vec![
                action(Highlight, Some("#C62828")),
                action(AssignCategory, Some(tr("Demo_Rule_PhishingCategory"))),
                action(MoveToTrash, None),
            ],
            ..rule(
                2,
                0,
                "Demo_Rule_Phishing",
                RuleExecutionMode::Simulation,
                &[
                    (RuleField::SenderDomain, RuleOperator::Equals, "example-bank.test"),
                    (RuleField::Subject, RuleOperator::Contains, "Neobvyklé přihlášení"),
                ],
            )
        },
        MailRule {
            actions: vec![
                action(Highlight, Some("#2E7D32")),
                action(AssignCategory, Some(tr("Demo_Rule_NewslettersCategory"))),
                action(SuppressNotification, None),
            ],
            ..rule(
                1,
                1,
                "Demo_Rule_Newsletters",
                RuleExecutionMode::Active,
                &[
                    (RuleField::SenderDomain, RuleOperator::EndsWith, "news.example.com"),
                    (RuleField::SenderAddress, RuleOperator::StartsWith, "novinky@"),
                ],
            )
        },
        MailRule {
            actions: vec![action(Highlight, Some("#F9A825")), action(AssignCategory, Some(tr("Demo_Rule_InvoicesCategory")))],
            ..rule(
                3,
                2,
                "Demo_Rule_Invoices",
                RuleExecutionMode::Active,
                &[(RuleField::Subject, RuleOperator::Contains, "Invoice"), (RuleField::Subject, RuleOperator::Contains, "Faktura")],
            )
        },
    ]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn example_rules_never_delete_anything() {
        let rules = rules();
        assert_eq!(rules.iter().map(|r| r.order).collect::<Vec<_>>(), [0, 1, 2]);
        assert_eq!(rules[0].id.to_string(), "6d3f1f0e-2b7a-4c1e-9a51-0c4d2e7b9a02");
        for rule in rules {
            assert!(!rule.destructive_actions_authorized);
            assert!(rule.mode == RuleExecutionMode::Simulation || !rule.actions.iter().any(|a| a.kind == RuleActionKind::MoveToTrash));
        }
    }
}
