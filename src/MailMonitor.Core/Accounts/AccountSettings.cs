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
