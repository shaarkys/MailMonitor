using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;

namespace MailMonitor.Core.Import;

/// <summary>
/// A proposed account. <see cref="Settings"/> is complete and valid for the account service except that it carries no
/// credentials: password accounts have <see cref="AuthenticationSettings.PasswordReference"/> = null ("password
/// required") and OAuth accounts have <see cref="OAuthAccountSettings.ProviderAccountId"/> = null ("sign-in required").
/// </summary>
public sealed record ImportedAccountDraft
{
    /// <summary>Stable key of the item inside its source (e.g. "Acc3", "server2"); used in <see cref="ImportSelection"/>.</summary>
    public required string ItemId { get; init; }

    /// <summary>Proposed settings, with a fresh <see cref="AccountId"/> that rules of the same plan refer to.</summary>
    public required AccountSettings Settings { get; init; }

    /// <summary>
    /// Optional second choice the UI may offer instead of <see cref="Settings"/>: for example Gmail over IMAP/POP with
    /// an app password when <see cref="Settings"/> proposes the Gmail API, or implicit TLS when STARTTLS is proposed.
    /// Has the same <see cref="AccountSettings.Id"/>.
    /// </summary>
    public AccountSettings? Alternative { get; init; }

    /// <summary>Name of the account in the source application (PopMan <c>Name</c>, Thunderbird server name).</summary>
    public required string SourceName { get; init; }

    public ImportItemStatus Status { get; init; } = ImportItemStatus.Ready;

    /// <summary>True when the user must enter a password or app password after the import.</summary>
    public bool RequiresPassword { get; init; }

    /// <summary>True when the user must sign in with OAuth after the import.</summary>
    public bool RequiresSignIn { get; init; }

    /// <summary>
    /// Whether the source had a saved password (PopMan: non-empty <c>Pass</c>); null when unknown (Thunderbird keeps
    /// passwords in its own store, which is never read). The password itself is never read or imported.
    /// </summary>
    public bool? SourceHadSavedPassword { get; init; }

    /// <summary>True when a plaintext source connection was changed to require TLS.</summary>
    public bool SecurityUpgraded { get; init; }

    /// <summary>Existing account this draft duplicates, if any.</summary>
    public AccountId? DuplicateOf { get; init; }

    /// <summary>Earlier draft of the same plan with the same identity, if any.</summary>
    public string? DuplicateOfItemId { get; init; }

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    public bool IsSelectedByDefault => Status != ImportItemStatus.Duplicate;
}

/// <summary>A proposed rule. Always in simulation mode without destructive authorization (spec 8.5, ADR 0012).</summary>
public sealed record ImportedRuleDraft
{
    /// <summary>Stable key inside the source (e.g. "rule@12", "blacklist", "whitelist").</summary>
    public required string ItemId { get; init; }

    public required MailRule Rule { get; init; }

    /// <summary>Original source text for traceability (rules file item; never contains secrets). Bounded in length.</summary>
    public string? OriginalText { get; init; }

    /// <summary>1-based first line in the source file.</summary>
    public int? Line { get; init; }

    /// <summary>
    /// SHA-256 (lower-case hex) of the rule's normalized source content. Identifies the rule across re-imports for
    /// duplicate detection; contains no readable source data.
    /// </summary>
    public string? ContentHash { get; init; }

    public ImportItemStatus Status { get; init; } = ImportItemStatus.Ready;

    /// <summary>Existing rule this draft duplicates (from an earlier import), if any.</summary>
    public Guid? DuplicateOf { get; init; }

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    public bool IsSelectedByDefault => Status != ImportItemStatus.Duplicate;
}

/// <summary>Something found in the source that is not imported (unsupported protocol, unparseable rule, ...).</summary>
public sealed record ImportUnsupportedItem
{
    /// <summary>Category such as "account", "rule", "setting", "list-entry".</summary>
    public required string Category { get; init; }

    /// <summary>Non-secret name (account name, key name, rule name); may be empty.</summary>
    public required string Name { get; init; }

    public required ImportNotice Reason { get; init; }
}

/// <summary>
/// Proposed changes to <see cref="GeneralSettings"/>. Null means "not present in the source, keep the current value".
/// </summary>
public sealed record ImportedGeneralSettings
{
    public bool? NotificationsEnabled { get; init; }

    public bool? HideNotificationDetails { get; init; }

    public TimeOnly? DoNotDisturbFrom { get; init; }

    public TimeOnly? DoNotDisturbUntil { get; init; }

    public bool? MinimizeToTray { get; init; }

    public bool? CloseToTray { get; init; }

    /// <summary>UI culture ("en", "cs") when the source language has a MailMonitor translation.</summary>
    public string? Language { get; init; }

    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];

    public bool HasChanges =>
        NotificationsEnabled is not null || HideNotificationDetails is not null || DoNotDisturbFrom is not null
        || MinimizeToTray is not null || CloseToTray is not null || Language is not null;

    /// <summary>Returns <paramref name="current"/> with every non-null proposal applied.</summary>
    public GeneralSettings ApplyTo(GeneralSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        var result = current with
        {
            NotificationsEnabled = NotificationsEnabled ?? current.NotificationsEnabled,
            HideNotificationDetails = HideNotificationDetails ?? current.HideNotificationDetails,
            MinimizeToTray = MinimizeToTray ?? current.MinimizeToTray,
            CloseToTray = CloseToTray ?? current.CloseToTray,
            Language = Language ?? current.Language,
        };

        // The do-not-disturb window is only meaningful as a pair.
        if (DoNotDisturbFrom is not null && DoNotDisturbUntil is not null)
        {
            result = result with { DoNotDisturbFrom = DoNotDisturbFrom, DoNotDisturbUntil = DoNotDisturbUntil };
        }

        return result;
    }
}

/// <summary>SHA-256 of one source file (or of the canonical registry snapshot) read for the plan.</summary>
public sealed record ImportSourceFingerprint(string LogicalName, string Sha256Hex, long Length);

/// <summary>
/// Everything a source proposes to import, with duplicates detected against the current configuration. Contains no
/// secrets. Pass it unchanged to <see cref="IImportService.ApplyAsync"/>; the source is re-read and its
/// <see cref="Fingerprints"/> compared, and the apply is refused if the source changed in between.
/// </summary>
public sealed record ImportPlan
{
    public required Guid PlanId { get; init; }

    public required ImportSourceLocation Location { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public ImportReadOptions Options { get; init; } = new();

    /// <summary>Name of the text encoding used for the main settings file (e.g. "windows-1252", "utf-8").</summary>
    public string? EncodingName { get; init; }

    public IReadOnlyList<ImportSourceFingerprint> Fingerprints { get; init; } = [];

    public IReadOnlyList<ImportedAccountDraft> Accounts { get; init; } = [];

    public IReadOnlyList<ImportedRuleDraft> Rules { get; init; } = [];

    public ImportedGeneralSettings? GeneralSettings { get; init; }

    public IReadOnlyList<ImportUnsupportedItem> Unsupported { get; init; } = [];

    /// <summary>Source-level notices (encoding, unknown keys, running application, ...).</summary>
    public IReadOnlyList<ImportNotice> Notices { get; init; } = [];
}
