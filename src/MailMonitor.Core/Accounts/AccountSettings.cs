using System.Text.Json.Serialization;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;

namespace MailMonitor.Core.Accounts;

/// <summary>Host, port and mandatory transport security of an IMAP/POP3 server.</summary>
public sealed record ServerEndpoint(string Host, int Port, TransportSecurity Security)
{
    public const int MinPort = 1;
    public const int MaxPort = 65535;
}

/// <summary>
/// OAuth binding of an account: which registry entry is used and, in advanced mode, which
/// user-supplied registration overrides it. Token audience and scopes are derived from the
/// registry entry and the selected protocol, never stored here.
/// </summary>
public sealed record OAuthAccountSettings
{
    /// <summary>Identifier of the entry in the OAuth provider registry (e.g. "microsoft", "google").</summary>
    public required string RegistrationId { get; init; }

    public OAuthConfigurationMode Mode { get; init; } = OAuthConfigurationMode.Standard;

    /// <summary>
    /// Provider-side account identifier remembered after sign-in (e.g. MSAL HomeAccountId or Google
    /// "sub"). Used for silent token acquisition; not a secret.
    /// </summary>
    public string? ProviderAccountId { get; init; }
}

/// <summary>Credentials binding. The secret itself lives only in the OS-protected secret store.</summary>
public sealed record AuthenticationSettings
{
    public AuthenticationKind Kind { get; init; } = AuthenticationKind.None;

    /// <summary>Opaque reference to a password / app password in <see cref="ISecretStore"/>.</summary>
    public SecretReference? PasswordReference { get; init; }

    public OAuthAccountSettings? OAuth { get; init; }
}

/// <summary>How an account appears in the navigation of the main window.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<FolderDisplayMode>))]
public enum FolderDisplayMode
{
    /// <summary>The account's monitored folders are shown as a tree under the account.</summary>
    FolderTree = 0,

    /// <summary>Only the account node; selecting it lists the messages of all monitored folders together.</summary>
    Flat = 1,
}

/// <summary>Read-state filter of an account's message list.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ReadStateFilter>))]
public enum ReadStateFilter
{
    All = 0,

    /// <summary>Unread messages and messages whose read state is unknown (POP3).</summary>
    UnreadOnly = 1,

    /// <summary>Only messages known to be read.</summary>
    ReadOnly = 2,
}

/// <summary>Per-account view preferences of the main window. Local only; never sent to a server.</summary>
public sealed record AccountViewSettings
{
    public FolderDisplayMode FolderDisplay { get; init; } = FolderDisplayMode.FolderTree;

    public ReadStateFilter ReadFilter { get; init; } = ReadStateFilter.All;

    /// <summary>Show only flagged messages of this account.</summary>
    public bool FlaggedOnly { get; init; }

    /// <summary>Group the message list by folder while the whole account is shown.</summary>
    public bool GroupByFolder { get; init; }
}

/// <summary>
/// Special folders that are excluded from "monitor all folders" unless included here. Folders with the
/// "All mail" role are never included (they duplicate every other folder).
/// </summary>
public sealed record AllFoldersMonitoringOptions
{
    public bool IncludeTrash { get; init; }

    public bool IncludeJunk { get; init; }

    public bool IncludeDrafts { get; init; }

    public bool IncludeSent { get; init; }
}

/// <summary>Per-account notification preferences.</summary>
public sealed record AccountNotificationSettings
{
    public bool Enabled { get; init; } = true;

    /// <summary>Sound to play; null means the global default, empty string means silent.</summary>
    public string? SoundName { get; init; }
}

/// <summary>
/// Persisted configuration of one account. Runtime status (last sync, last error, auth status)
/// is deliberately not part of the configuration; it lives in the local state database.
/// </summary>
public sealed record AccountSettings
{
    public required AccountId Id { get; init; }

    public required string DisplayName { get; init; }

    public required MailProtocol Protocol { get; init; }

    /// <summary>Identifier of the provider preset this account was created from, if any.</summary>
    public string? PresetId { get; init; }

    public string? EmailAddress { get; init; }

    /// <summary>Login name where it differs from the e-mail address (IMAP/POP3).</summary>
    public string? UserName { get; init; }

    /// <summary>Server endpoint for IMAP/POP3; null for API-based providers.</summary>
    public ServerEndpoint? Server { get; init; }

    public AuthenticationSettings Authentication { get; init; } = new();

    public AccessMode AccessMode { get; init; } = AccessMode.ReadOnly;

    public bool IsEnabled { get; init; } = true;

    /// <summary>Provider folder / label identifiers to monitor. Empty means the provider's inbox.</summary>
    public IReadOnlyList<string> MonitoredFolders { get; init; } = [];

    /// <summary>
    /// Monitors every folder the provider lists (discovered on each synchronization) instead of
    /// <see cref="MonitoredFolders"/>, except the special folders excluded by <see cref="AllFolders"/>.
    /// Ignored by providers without folders (POP3). Default false (older files load with the inbox / explicit list).
    /// </summary>
    public bool MonitorAllFolders { get; init; }

    /// <summary>Which special folders are included when <see cref="MonitorAllFolders"/> is set.</summary>
    public AllFoldersMonitoringOptions AllFolders { get; init; } = new();

    /// <summary>
    /// Folder identifiers the user excluded while <see cref="MonitorAllFolders"/> is set: they and their subfolders are neither
    /// checked nor shown. The inbox cannot be excluded.
    /// </summary>
    public IReadOnlyList<string> ExcludedFolders { get; init; } = [];

    /// <summary>How the account is shown in the main window (folder tree or flat list, read-state filter). Purely local.</summary>
    public AccountViewSettings View { get; init; } = new();

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(5);

    public AccountNotificationSettings Notifications { get; init; } = new();

    /// <summary>Account colour as #RRGGBB, or null for the default.</summary>
    public string? Color { get; init; }

    /// <summary>Display order in the account list.</summary>
    public int SortOrder { get; init; }

    /// <summary>Identifiers of rules explicitly assigned to this account (empty = rules decide by scope).</summary>
    public IReadOnlyList<Guid> RuleIds { get; init; } = [];

    public static readonly TimeSpan MinimumPollInterval = TimeSpan.FromMinutes(1);
}
