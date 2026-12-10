namespace MailMonitor.Core.Rules;

/// <summary>Pure, deterministic evaluation of local mail rules against a message. Performs no I/O.</summary>
public interface IRuleEvaluator
{
    /// <summary>
    /// Evaluates <paramref name="rules"/> against the message in <paramref name="context"/>. Never throws for
    /// problems inside rules (bad patterns, timeouts, invalid values); those are reported as warnings.
    /// </summary>
    RuleEvaluationResult Evaluate(IReadOnlyList<MailRule> rules, RuleEvaluationContext context);
}

/// <summary>Limits applied by <see cref="RuleEvaluator"/> to bound the cost of untrusted rule/message combinations.</summary>
public sealed class RuleEvaluatorOptions
{
    /// <summary>Largest accepted <see cref="RegexTimeout"/>.</summary>
    public static readonly TimeSpan MaxRegexTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Match timeout for each regular expression / wildcard evaluation. Default 100 ms.</summary>
    public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Maximum nesting depth of condition groups; the root group has depth 1. Default 8.</summary>
    public int MaxConditionDepth { get; init; } = 8;

    /// <summary>Maximum length of a regular expression or wildcard pattern. Default 1000.</summary>
    public int MaxPatternLength { get; init; } = 1000;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> when a limit is outside its valid range.</summary>
    public void Validate()
    {
        if (RegexTimeout <= TimeSpan.Zero || RegexTimeout > MaxRegexTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RegexTimeout), RegexTimeout, $"RegexTimeout must be greater than zero and at most {MaxRegexTimeout}.");
        }

        if (MaxConditionDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConditionDepth), MaxConditionDepth, "MaxConditionDepth must be at least 1.");
        }

        if (MaxPatternLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPatternLength), MaxPatternLength, "MaxPatternLength must be at least 1.");
        }
    }
}
