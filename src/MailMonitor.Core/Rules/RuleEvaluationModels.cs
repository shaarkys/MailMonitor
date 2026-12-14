using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Rules;

/// <summary>Input for a single rule evaluation of one message.</summary>
/// <param name="Message">Message metadata as retrieved from the server.</param>
/// <param name="NowUtc">Evaluation time, used for <see cref="RuleField.AgeMinutes"/>. Supply it from a <see cref="TimeProvider"/>.</param>
public sealed record RuleEvaluationContext(MessageSummary Message, DateTimeOffset NowUtc)
{
    /// <summary>Plain-text body when it was explicitly retrieved; null means "not retrieved" (body conditions are unknown).</summary>
    public string? PlainTextBody { get; init; }

    /// <summary>Display name of the owning account, matched by <see cref="RuleField.Account"/> in addition to the account ID.</summary>
    public string? AccountDisplayName { get; init; }
}

/// <summary>A rule whose conditions evaluated to definitely true.</summary>
/// <param name="Rule">The matching rule.</param>
/// <param name="Actions">
/// Actions the rule performs (active rules) or would perform (simulation rules), after removing actions that are not
/// executable: invalid actions, unauthorized or protected destructive actions and, for active rules, destructive
/// actions that conflict with an earlier destructive action. Every removal produces a warning.
/// </param>
/// <param name="IsSimulation">
/// True when the rule is not in <see cref="RuleExecutionMode.Active"/> mode: its server actions are never executed and it
/// never suppresses a notification or selects its sound; only its display actions (highlight, category) are shown as a
/// preview.
/// </param>
public sealed record RuleMatch(MailRule Rule, IReadOnlyList<RuleAction> Actions, bool IsSimulation);

/// <summary>Outcome of evaluating an ordered rule set against one message.</summary>
/// <param name="Matches">All matching rules (active and simulation) in evaluation order.</param>
/// <param name="EffectiveActions">Actions that may actually be executed, in rule order; contributed only by active rules.</param>
/// <param name="IsProtected">True when an active matching rule carried a <see cref="RuleActionKind.Protect"/> action.</param>
/// <param name="Warnings">Problems encountered while evaluating (timeouts, invalid patterns, blocked actions, ...).</param>
public sealed record RuleEvaluationResult(
    IReadOnlyList<RuleMatch> Matches,
    IReadOnlyList<RuleAction> EffectiveActions,
    bool IsProtected,
    IReadOnlyList<RuleEvaluationWarning> Warnings)
{
    public static RuleEvaluationResult Empty { get; } = new([], [], false, []);
}

/// <summary>Category of a <see cref="RuleEvaluationWarning"/>.</summary>
public enum RuleWarningKind
{
    /// <summary>A regular expression or wildcard exceeded the configured match timeout; the condition is unknown.</summary>
    RegexTimeout = 0,

    /// <summary>The regular expression could not be parsed; the condition is unknown.</summary>
    InvalidPattern = 1,

    /// <summary>The pattern exceeded <see cref="RuleEvaluatorOptions.MaxPatternLength"/>; the condition is unknown.</summary>
    PatternTooLong = 2,

    /// <summary>A numeric condition value is not an integer; the condition is unknown.</summary>
    InvalidNumber = 3,

    /// <summary>The operator is not applicable to the field, or the field/operator is not a known value.</summary>
    OperatorNotSupported = 4,

    /// <summary>A header condition has no header name; the condition is unknown.</summary>
    MissingHeaderName = 5,

    /// <summary>Nesting exceeded <see cref="RuleEvaluatorOptions.MaxConditionDepth"/>; the group is unknown.</summary>
    DepthExceeded = 6,

    /// <summary>A destructive action was dropped because the rule lacks <see cref="MailRule.DestructiveActionsAuthorized"/>.</summary>
    DestructiveActionNotAuthorized = 7,

    /// <summary>A destructive action was dropped because the message is protected.</summary>
    DestructiveActionProtected = 8,

    /// <summary>A destructive action was dropped because an earlier destructive action was already selected.</summary>
    ConflictingDestructiveAction = 9,

    /// <summary>An action was dropped because its kind is unknown or its argument is missing.</summary>
    InvalidAction = 10,

    /// <summary>A simulation rule with <see cref="MailRule.StopProcessing"/> matched; processing continued because simulation rules never affect execution.</summary>
    SimulatedStopProcessing = 11,

    /// <summary>
    /// Reported by rule processing (not by the evaluator): a body condition could not be evaluated because the body was
    /// not retrieved (disabled, too large, fetch budget exhausted, provider error); the condition counted as not matched.
    /// </summary>
    BodyUnavailable = 12,

    /// <summary>Reported by rule processing: the maximum number of destructive actions per run was reached; the rest were skipped.</summary>
    DestructiveLimitReached = 13,
}

/// <summary>
/// A non-fatal problem found during evaluation. <see cref="Message"/> never contains message content
/// (subject, addresses, headers or body); it only describes the rule configuration.
/// </summary>
public sealed record RuleEvaluationWarning(Guid RuleId, string RuleName, RuleWarningKind Kind, string Message);
