using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Rules;

/// <summary>What happened to one rule action on one message.</summary>
public enum RuleHistoryOutcome
{
    /// <summary>A simulation rule would have performed the action; nothing was sent to the server.</summary>
    Simulated = 0,

    /// <summary>The action was sent and the server confirmed it (or, for POP3 deletions, accepted it pending QUIT).</summary>
    Executed = 1,

    /// <summary>The action was not attempted; <see cref="RuleHistoryEntry.Reason"/> says why.</summary>
    Skipped = 2,

    /// <summary>The action was attempted and failed, was rejected locally or has an unknown outcome.</summary>
    Failed = 3,
}

/// <summary>Stable reason codes of <see cref="RuleHistoryEntry.Reason"/> (the UI localizes them).</summary>
public static class RuleHistoryReasons
{
    /// <summary>The account is read-only (<see cref="AccessMode.ReadOnly"/>).</summary>
    public const string ReadOnlyAccount = nameof(ReadOnlyAccount);

    /// <summary>The rule has destructive actions without <see cref="MailRule.DestructiveActionsAuthorized"/>.</summary>
    public const string NotAuthorized = nameof(NotAuthorized);

    /// <summary>An earlier (or the same) matching rule protects the message.</summary>
    public const string Protected = nameof(Protected);

    /// <summary>Another destructive action was already selected for the message.</summary>
    public const string ConflictingDestructiveAction = nameof(ConflictingDestructiveAction);

    /// <summary>The per-run maximum of destructive actions was reached.</summary>
    public const string DestructiveLimitReached = nameof(DestructiveLimitReached);

    /// <summary>The message already has the requested state (read, flagged).</summary>
    public const string AlreadyApplied = nameof(AlreadyApplied);

    /// <summary>
    /// The same message (same Message-ID, sender and subject) was already processed by this rule definition under another
    /// provider key, for example before it was moved back from the trash or before the server reset its UIDs.
    /// </summary>
    public const string AlreadyProcessed = nameof(AlreadyProcessed);

    /// <summary>The server accepted a deletion that is confirmed only later (POP3 LOGIN-DELAY).</summary>
    public const string PendingConfirmation = nameof(PendingConfirmation);

    /// <summary>The outcome is unknown (connection lost after sending); never retried automatically.</summary>
    public const string Ambiguous = nameof(Ambiguous);

    /// <summary>
    /// The provider keeps no read state on the server (POP3): a Mark read action set the read state in this application only.
    /// </summary>
    public const string LocalOnly = nameof(LocalOnly);
}

/// <summary>
/// One entry of the rule execution history. Never contains message bodies, addresses or headers; the subject is kept
/// truncated (<see cref="MaxSubjectLength"/>) because the same text is already shown in the message list.
/// </summary>
public sealed record RuleHistoryEntry
{
    public const int MaxSubjectLength = 120;
    public const int MaxRuleNameLength = 200;
    public const int MaxReasonLength = 200;

    /// <summary>Store-assigned identifier (0 before the entry is stored).</summary>
    public long Id { get; init; }

    public required DateTimeOffset TimeUtc { get; init; }

    public required Guid RuleId { get; init; }

    public required string RuleName { get; init; }

    public required MessageKey Message { get; init; }

    public required RuleActionKind Action { get; init; }

    /// <summary>Action argument (colour, category, folder ID); never message content.</summary>
    public string? ActionArgument { get; init; }

    public required RuleHistoryOutcome Outcome { get; init; }

    /// <summary>A <see cref="RuleHistoryReasons"/> code or an operation error code (e.g. "CapabilityMissing").</summary>
    public string? Reason { get; init; }

    /// <summary>Truncated message subject, for display.</summary>
    public string? Subject { get; init; }
}

/// <summary>Filter for <see cref="IRuleHistoryStore.QueryAsync"/>; newest entries first.</summary>
public sealed record RuleHistoryQuery
{
    public const int MaxLimit = 5000;

    public Guid? RuleId { get; init; }

    public AccountId? AccountId { get; init; }

    public int Limit { get; init; } = 200;
}

/// <summary>
/// Bounded, persistent rule execution history (spec 8.5 "rule-specific execution history"). Implementations keep at
/// most a fixed number of entries and drop entries older than a retention period.
/// </summary>
public interface IRuleHistoryStore
{
    Task AppendAsync(IReadOnlyList<RuleHistoryEntry> entries, CancellationToken cancellationToken);

    Task<IReadOnlyList<RuleHistoryEntry>> QueryAsync(RuleHistoryQuery query, CancellationToken cancellationToken);

    /// <summary>Deletes the history of one rule, or everything when <paramref name="ruleId"/> is null.</summary>
    Task ClearAsync(Guid? ruleId, CancellationToken cancellationToken);
}

/// <summary>How a ledger entry was produced; part of the ledger key.</summary>
public enum RuleLedgerDisposition
{
    /// <summary>The action was sent to the server (whatever the outcome). Never sent again for the same key.</summary>
    Attempted = 0,

    /// <summary>A simulation rule recorded the action.</summary>
    Simulated = 1,

    /// <summary>The action was skipped for a lasting reason (read-only, not authorized, protected, already applied).</summary>
    Skipped = 2,
}

/// <summary>
/// Identity of "this rule definition did this action to this message". <see cref="RuleContentHash"/> is
/// <see cref="RuleFingerprint.ComputeRule"/>, so editing a rule's conditions or actions (or authorizing it) makes it a new
/// definition, while renaming or re-ordering does not.
/// </summary>
public readonly record struct RuleLedgerKey(
    Guid RuleId,
    string RuleContentHash,
    MessageKey Message,
    RuleActionKind Action,
    RuleLedgerDisposition Disposition,
    string? Detail = null);

/// <summary>
/// Persistent loop protection: every rule action is executed (or simulated, or reported as skipped) at most once per
/// message and rule definition, also across re-synchronizations, re-evaluations and restarts.
/// </summary>
public interface IRuleActionLedger
{
    /// <summary>Atomically records <paramref name="key"/>. Returns false when it was recorded before.</summary>
    Task<bool> TryRecordAsync(RuleLedgerKey key, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="key"/> was recorded before.</summary>
    Task<bool> ContainsAsync(RuleLedgerKey key, CancellationToken cancellationToken);
}

/// <summary>Extracts readable plain text from a raw RFC 5322 message for <see cref="RuleField.Body"/> conditions.</summary>
public interface IMessageBodyTextExtractor
{
    /// <summary>
    /// Returns the plain text (HTML converted to text, nothing executed or loaded) truncated to
    /// <paramref name="maxChars"/>, an empty string for a message without a text body, or null when the message
    /// cannot be parsed within the extractor's limits.
    /// </summary>
    Task<string?> ExtractPlainTextAsync(Stream rawMessage, int maxChars, CancellationToken cancellationToken);
}
