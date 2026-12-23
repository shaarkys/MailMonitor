using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Rules;

/// <summary>Message attribute a condition inspects.</summary>
public enum RuleField
{
    SenderAddress = 0,
    SenderDisplayName = 1,
    SenderDomain = 2,
    Subject = 3,

    /// <summary>Any To/Cc recipient address.</summary>
    Recipient = 4,

    SizeBytes = 5,

    /// <summary>Age in whole minutes since <c>ReceivedUtc</c>.</summary>
    AgeMinutes = 6,

    /// <summary>A named header (<see cref="RuleCondition.HeaderName"/>); requires the header in the metadata.</summary>
    Header = 7,

    /// <summary>Plain-text body. Only evaluated when the body was explicitly retrieved; otherwise "unknown".</summary>
    Body = 8,

    HasAttachments = 9,
    Account = 10,
    Folder = 11,
    IsRead = 12,
}

public enum RuleOperator
{
    Equals = 0,
    Contains = 1,
    StartsWith = 2,
    EndsWith = 3,

    /// <summary>Glob with <c>*</c> and <c>?</c>.</summary>
    Wildcard = 4,

    /// <summary>.NET regular expression evaluated with a hard timeout.</summary>
    Regex = 5,

    GreaterThan = 6,
    LessThan = 7,
    GreaterOrEqual = 8,
    LessOrEqual = 9,

    /// <summary>Boolean fields: the field is true.</summary>
    IsTrue = 10,

    /// <summary>Boolean fields: the field is false.</summary>
    IsFalse = 11,
}

/// <summary>A single comparison. <see cref="Negate"/> inverts the result.</summary>
public sealed record RuleCondition
{
    public required RuleField Field { get; init; }

    public required RuleOperator Operator { get; init; }

    public string Value { get; init; } = string.Empty;

    /// <summary>Header name for <see cref="RuleField.Header"/>.</summary>
    public string? HeaderName { get; init; }

    public bool CaseSensitive { get; init; }

    public bool Negate { get; init; }
}

public enum RuleGroupMode
{
    /// <summary>All children must match (AND).</summary>
    All = 0,

    /// <summary>At least one child must match (OR).</summary>
    Any = 1,
}

/// <summary>Boolean combination of conditions and nested groups.</summary>
public sealed record RuleConditionGroup
{
    public RuleGroupMode Mode { get; init; } = RuleGroupMode.All;

    public IReadOnlyList<RuleCondition> Conditions { get; init; } = [];

    public IReadOnlyList<RuleConditionGroup> Groups { get; init; } = [];

    public bool Negate { get; init; }
}

public enum RuleActionKind
{
    Highlight = 0,
    AssignCategory = 1,
    SuppressNotification = 2,
    PlaySound = 3,
    Flag = 4,
    MarkRead = 5,
    MoveToTrash = 6,
    MoveToFolder = 7,
    ReportSpam = 8,

    /// <summary>Exempts the message from destructive actions of later rules (PopMan "Protect" / white list).</summary>
    Protect = 9,

    /// <summary>
    /// Marks the message for deletion in this application only (PopMan "MarkForDelete"); the user later deletes the marked
    /// messages with "Delete marked". Not destructive and no server change: it needs neither the destructive authorization
    /// nor an account in manage mode. A protected message is not marked.
    /// </summary>
    MarkForDeletion = 10,
}

public sealed record RuleAction
{
    public required RuleActionKind Kind { get; init; }

    /// <summary>Colour (#RRGGBB), category name, sound name or folder ID depending on <see cref="Kind"/>.</summary>
    public string? Argument { get; init; }

    /// <summary>True for actions that change server state and may lose the message from view.</summary>
    public bool IsDestructive => Kind is RuleActionKind.MoveToTrash or RuleActionKind.MoveToFolder or RuleActionKind.ReportSpam;

    /// <summary>True for actions that change server state at all.</summary>
    public bool ChangesServerState => IsDestructive || Kind is RuleActionKind.Flag or RuleActionKind.MarkRead;

    /// <summary>
    /// True for actions executed once per message with a rule history entry and a ledger record: the server-changing actions
    /// and the local <see cref="RuleActionKind.MarkForDeletion"/>.
    /// </summary>
    public bool IsExecutedPerMessage => ChangesServerState || Kind == RuleActionKind.MarkForDeletion;
}

public enum RuleExecutionMode
{
    /// <summary>Evaluate and record what would happen; never change server state.</summary>
    Simulation = 0,

    /// <summary>Execute actions. Destructive actions additionally need <see cref="MailRule.DestructiveActionsAuthorized"/>.</summary>
    Active = 1,
}

/// <summary>A local filter rule. Rules are evaluated in ascending <see cref="Order"/>.</summary>
public sealed record MailRule
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public bool IsEnabled { get; init; } = true;

    /// <summary>New and imported rules default to simulation (spec section 8.5).</summary>
    public RuleExecutionMode Mode { get; init; } = RuleExecutionMode.Simulation;

    /// <summary>Explicit user authorization for destructive actions; false for imported rules until reviewed.</summary>
    public bool DestructiveActionsAuthorized { get; init; }

    public int Order { get; init; }

    public bool StopProcessing { get; init; }

    /// <summary>Accounts the rule applies to; empty means all accounts.</summary>
    public IReadOnlyList<AccountId> AccountScope { get; init; } = [];

    public RuleConditionGroup Conditions { get; init; } = new();

    public IReadOnlyList<RuleAction> Actions { get; init; } = [];
}
