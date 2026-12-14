using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Example rules for demo mode (<c>--demo</c> with freshly created demo accounts). They match the synthetic senders of the
/// mock provider and are never added to a configuration that already has accounts or rules.
/// </summary>
internal static class DemoRules
{
    /// <summary>Well-known IDs, so tests and screenshots can find the rules.</summary>
    public static readonly Guid NewslettersId = new("6d3f1f0e-2b7a-4c1e-9a51-0c4d2e7b9a01");
    public static readonly Guid PhishingId = new("6d3f1f0e-2b7a-4c1e-9a51-0c4d2e7b9a02");
    public static readonly Guid InvoicesId = new("6d3f1f0e-2b7a-4c1e-9a51-0c4d2e7b9a03");

    public static IReadOnlyList<MailRule> Create() =>
    [
        // First: a suspicious message is highlighted red and would go to Trash, but only in simulation (the history
        // shows "would move to Trash, not authorized").
        new MailRule
        {
            Id = PhishingId,
            Name = Strings.Demo_Rule_Phishing,
            Order = 0,
            Mode = RuleExecutionMode.Simulation,
            Conditions = new RuleConditionGroup
            {
                Mode = RuleGroupMode.Any,
                Conditions =
                [
                    new RuleCondition { Field = RuleField.SenderDomain, Operator = RuleOperator.Equals, Value = "example-bank.test" },
                    new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "Neobvyklé přihlášení" },
                ],
            },
            Actions =
            [
                new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#C62828" },
                new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = Strings.Demo_Rule_PhishingCategory },
                new RuleAction { Kind = RuleActionKind.MoveToTrash },
            ],
        },
        new MailRule
        {
            Id = NewslettersId,
            Name = Strings.Demo_Rule_Newsletters,
            Order = 1,
            Mode = RuleExecutionMode.Active,
            Conditions = new RuleConditionGroup
            {
                Mode = RuleGroupMode.Any,
                Conditions =
                [
                    new RuleCondition { Field = RuleField.SenderDomain, Operator = RuleOperator.EndsWith, Value = "news.example.com" },
                    new RuleCondition { Field = RuleField.SenderAddress, Operator = RuleOperator.StartsWith, Value = "novinky@" },
                ],
            },
            Actions =
            [
                new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#2E7D32" },
                new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = Strings.Demo_Rule_NewslettersCategory },
                new RuleAction { Kind = RuleActionKind.SuppressNotification },
            ],
        },
        new MailRule
        {
            Id = InvoicesId,
            Name = Strings.Demo_Rule_Invoices,
            Order = 2,
            Mode = RuleExecutionMode.Active,
            Conditions = new RuleConditionGroup
            {
                Mode = RuleGroupMode.Any,
                Conditions =
                [
                    new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "Invoice" },
                    new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "Faktura" },
                ],
            },
            Actions =
            [
                new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#F9A825" },
                new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = Strings.Demo_Rule_InvoicesCategory },
            ],
        },
    ];
}
