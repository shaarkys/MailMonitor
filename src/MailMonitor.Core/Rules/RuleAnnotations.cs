using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Rules;

/// <summary>
/// Local (never server-side) result of the rules for one message: highlight colour, categories, matched rules,
/// notification suppression and sound request. Produced from the actions of every matching rule, active or simulation:
/// simulation only prevents changes of server state, local actions are always applied (docs/architecture/rules.md).
/// </summary>
public sealed record RuleAnnotation
{
    /// <summary>Maximum number of categories kept per message.</summary>
    public const int MaxCategories = 16;

    /// <summary>Maximum length of one category.</summary>
    public const int MaxCategoryLength = 100;

    /// <summary>Maximum number of matched rules kept per message.</summary>
    public const int MaxMatchedRules = 32;

    public required MessageKey Key { get; init; }

    /// <summary>
    /// <see cref="RuleFingerprint.ComputeEvaluationInputs"/> of the rule set and account settings that produced this
    /// annotation (annotations written by earlier versions carry <see cref="RuleFingerprint.ComputeRuleSet"/> and are
    /// simply recomputed once).
    /// </summary>
    public required string RuleSetHash { get; init; }

    public DateTimeOffset EvaluatedUtc { get; init; }

    /// <summary>Highlight colour (#RRGGBB, upper case) of the first matching rule with a valid Highlight action.</summary>
    public string? HighlightColor { get; init; }

    /// <summary>Categories in rule order, without duplicates (case-insensitive).</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>IDs of the matching rules in evaluation order; parallel to <see cref="MatchedRuleNames"/>.</summary>
    public IReadOnlyList<Guid> MatchedRuleIds { get; init; } = [];

    public IReadOnlyList<string> MatchedRuleNames { get; init; } = [];

    /// <summary>A matching rule asked not to announce the message (it is still listed).</summary>
    public bool SuppressNotification { get; init; }

    /// <summary>A matching rule asked for a notification sound.</summary>
    public bool SoundRequested { get; init; }

    /// <summary>Sound name of the first PlaySound action with an argument; null = the account's or default sound.</summary>
    public string? SoundName { get; init; }

    /// <summary>True when at least one rule matched.</summary>
    public bool HasMatches => MatchedRuleIds.Count > 0;

    /// <summary>Compares the rule-derived content, ignoring <see cref="EvaluatedUtc"/>.</summary>
    public bool HasSameContent(RuleAnnotation? other) =>
        other is not null
        && Key == other.Key
        && string.Equals(RuleSetHash, other.RuleSetHash, StringComparison.Ordinal)
        && string.Equals(HighlightColor, other.HighlightColor, StringComparison.Ordinal)
        && Categories.SequenceEqual(other.Categories, StringComparer.Ordinal)
        && MatchedRuleIds.SequenceEqual(other.MatchedRuleIds)
        && MatchedRuleNames.SequenceEqual(other.MatchedRuleNames, StringComparer.Ordinal)
        && SuppressNotification == other.SuppressNotification
        && SoundRequested == other.SoundRequested
        && string.Equals(SoundName, other.SoundName, StringComparison.Ordinal);
}

/// <summary>
/// Persistent store of <see cref="RuleAnnotation"/>s (one per cached message). The store is part of the
/// non-authoritative cache: annotations can be recomputed at any time from the rules and the cached metadata.
/// </summary>
public interface IRuleAnnotationStore
{
    Task<RuleAnnotation?> GetAsync(MessageKey key, CancellationToken cancellationToken);

    /// <summary>Annotations of the given messages; messages without an annotation are absent from the result.</summary>
    Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>> GetManyAsync(IReadOnlyCollection<MessageKey> keys, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces annotations in one transaction. Annotations of messages that are not cached are ignored.</summary>
    Task SaveAsync(IReadOnlyList<RuleAnnotation> annotations, CancellationToken cancellationToken);

    /// <summary>
    /// Up to <paramref name="limit"/> keys of cached, not removed messages (of one account, or of all accounts when
    /// null) whose annotation is missing or was computed by another rule set, newest first.
    /// </summary>
    Task<IReadOnlyList<MessageKey>> GetStaleKeysAsync(string ruleSetHash, AccountId? accountId, int limit, CancellationToken cancellationToken);

    /// <summary>Deletes every annotation (used when no rule is enabled any more).</summary>
    Task ClearAsync(CancellationToken cancellationToken);
}

/// <summary>Raised when stored annotations changed, so message lists can refresh.</summary>
public sealed class RuleAnnotationsChangedEventArgs : EventArgs
{
    /// <summary>Account whose annotations changed; null when annotations of several accounts changed (recomputation).</summary>
    public AccountId? AccountId { get; init; }

    /// <summary>Changed messages; empty together with <see cref="IsBulkChange"/> for a recomputation of many messages.</summary>
    public IReadOnlyList<MessageKey> Keys { get; init; } = [];

    /// <summary>True when many messages may have changed and a full refresh is appropriate.</summary>
    public bool IsBulkChange { get; init; }
}
