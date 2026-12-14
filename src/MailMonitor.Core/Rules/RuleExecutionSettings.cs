namespace MailMonitor.Core.Rules;

/// <summary>
/// Rule execution options (<c>ruleExecution</c> in settings.json). The maximum number of destructive rule actions per
/// run is <see cref="Configuration.GeneralSettings.MaxDestructiveRuleActionsPerRun"/>. Out-of-range values are clamped
/// when used, never rejected, so a hand-edited file cannot disable the application.
/// </summary>
public sealed record RuleExecutionSettings
{
    public const int MinBodyFetchBytes = 16 * 1024;
    public const int MaxBodyFetchBytesLimit = 4 * 1024 * 1024;
    public const int MinBodyTextChars = 1024;
    public const int MaxBodyTextCharsLimit = 256 * 1024;
    public const int MaxBodyFetchesPerCycleLimit = 500;

    /// <summary>
    /// Allows downloading message content for rules with body conditions (PopMan "Message"). Only done when an enabled
    /// rule that applies to the account needs the body. Off: body conditions never match (docs/privacy.md).
    /// </summary>
    public bool AllowBodyFetchForRules { get; init; } = true;

    /// <summary>Messages larger than this (raw size in bytes) are not downloaded for rules; body conditions do not match.</summary>
    public int MaxBodyFetchBytes { get; init; } = 256 * 1024;

    /// <summary>Characters of extracted plain text that body conditions see (the rest is ignored).</summary>
    public int MaxBodyTextChars { get; init; } = 64 * 1024;

    /// <summary>Upper bound of body downloads per synchronization cycle, on-demand run or recomputation pass.</summary>
    public int MaxBodyFetchesPerCycle { get; init; } = 50;

    public int EffectiveMaxBodyFetchBytes => Math.Clamp(MaxBodyFetchBytes, MinBodyFetchBytes, MaxBodyFetchBytesLimit);

    public int EffectiveMaxBodyTextChars => Math.Clamp(MaxBodyTextChars, MinBodyTextChars, MaxBodyTextCharsLimit);

    public int EffectiveMaxBodyFetchesPerCycle => Math.Clamp(MaxBodyFetchesPerCycle, 0, MaxBodyFetchesPerCycleLimit);
}
