using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;

namespace MailMonitor.Core.Tests.Rules;

/// <summary>Builders for rule engine tests.</summary>
internal static class RuleTestData
{
    public static readonly AccountId Account = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    public static readonly AccountId OtherAccount = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    public static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    public static MessageSummary Message(Func<MessageSummary, MessageSummary>? customize = null)
    {
        var message = new MessageSummary
        {
            Key = new MessageKey(Account, "uid-1"),
            FolderIds = ["INBOX"],
            Subject = "Quarterly report",
            From = new MailAddress("Alice Example", "alice@example.com"),
            To = [new MailAddress("Bob", "bob@contoso.org"), new MailAddress(null, "carol@fabrikam.net")],
            ReceivedUtc = Now.AddMinutes(-90),
            SizeBytes = 2048,
            IsRead = false,
            HasAttachments = true,
            Headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Spam-Flag"] = ["NO"],
                ["Received"] = ["from a.example", "from b.example"],
            },
        };

        return customize is null ? message : customize(message);
    }

    public static RuleEvaluationContext Context(MessageSummary? message = null, string? body = null, string? accountName = null) =>
        new(message ?? Message(), Now) { PlainTextBody = body, AccountDisplayName = accountName };

    public static RuleCondition Condition(
        RuleField field,
        RuleOperator op,
        string value = "",
        bool caseSensitive = false,
        bool negate = false,
        string? headerName = null) =>
        new()
        {
            Field = field,
            Operator = op,
            Value = value,
            CaseSensitive = caseSensitive,
            Negate = negate,
            HeaderName = headerName,
        };

    public static MailRule Rule(
        RuleConditionGroup conditions,
        int order = 0,
        RuleExecutionMode mode = RuleExecutionMode.Active,
        bool authorized = false,
        bool stopProcessing = false,
        IReadOnlyList<RuleAction>? actions = null,
        Guid? id = null,
        string name = "rule") =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            Order = order,
            Mode = mode,
            DestructiveActionsAuthorized = authorized,
            StopProcessing = stopProcessing,
            Conditions = conditions,
            Actions = actions ?? [Highlight()],
        };

    public static MailRule Rule(RuleCondition condition, int order = 0, RuleExecutionMode mode = RuleExecutionMode.Active, bool authorized = false, bool stopProcessing = false, IReadOnlyList<RuleAction>? actions = null, Guid? id = null, string name = "rule") =>
        Rule(Group(RuleGroupMode.All, condition), order, mode, authorized, stopProcessing, actions, id, name);

    public static RuleConditionGroup Group(RuleGroupMode mode, params RuleCondition[] conditions) =>
        new() { Mode = mode, Conditions = conditions };

    public static RuleAction Highlight(string color = "#FF0000") => new() { Kind = RuleActionKind.Highlight, Argument = color };

    public static RuleAction Trash() => new() { Kind = RuleActionKind.MoveToTrash };

    public static RuleAction Protect() => new() { Kind = RuleActionKind.Protect };

    public static RuleAction Move(string? folder) => new() { Kind = RuleActionKind.MoveToFolder, Argument = folder };

    public static RuleCondition SubjectContains(string value) => Condition(RuleField.Subject, RuleOperator.Contains, value);

    /// <summary>Evaluates a single condition in an active rule; returns whether it matched and the warnings.</summary>
    public static (bool Matched, IReadOnlyList<RuleEvaluationWarning> Warnings) EvaluateCondition(
        RuleCondition condition,
        RuleEvaluationContext? context = null,
        RuleEvaluator? evaluator = null)
    {
        var result = (evaluator ?? new RuleEvaluator()).Evaluate([Rule(condition)], context ?? Context());
        return (result.Matches.Count == 1, result.Warnings);
    }

    public static bool Matches(RuleCondition condition, RuleEvaluationContext? context = null) =>
        EvaluateCondition(condition, context).Matched;
}
