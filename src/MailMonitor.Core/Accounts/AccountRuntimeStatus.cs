namespace MailMonitor.Core.Accounts;

public enum AccountConnectionState
{
    Unknown = 0,
    Idle = 1,
    Synchronizing = 2,
    Error = 3,
    Paused = 4,
    Disabled = 5,
}

public enum AuthenticationStatus
{
    Unknown = 0,
    Valid = 1,

    /// <summary>Interactive sign-in or a new password is required (expired/revoked credentials).</summary>
    InteractionRequired = 2,

    /// <summary>Blocked by provider or organizational policy (e.g. Conditional Access, disabled IMAP).</summary>
    BlockedByPolicy = 3,

    /// <summary>Secure credential storage is unavailable, so the credential cannot be loaded.</summary>
    CredentialStoreUnavailable = 4,
}

/// <summary>Volatile/diagnostic state of an account, persisted in the local state database.</summary>
public sealed record AccountRuntimeStatus
{
    public required AccountId AccountId { get; init; }

    public AccountConnectionState State { get; init; } = AccountConnectionState.Unknown;

    public AuthenticationStatus Authentication { get; init; } = AuthenticationStatus.Unknown;

    public DateTimeOffset? LastAttemptUtc { get; init; }

    public DateTimeOffset? LastSuccessUtc { get; init; }

    /// <summary>
    /// When the next synchronization is due. For a <see cref="AccountConnectionState.Disabled"/> account this is
    /// <see langword="null"/>, except after failures (<see cref="ConsecutiveFailures"/> &gt; 0): then it keeps the
    /// earliest time the next attempt may start (backoff, <c>Retry-After</c> or non-retryable delay), which is
    /// honoured when the account is enabled again.
    /// </summary>
    public DateTimeOffset? NextScheduledUtc { get; init; }

    /// <summary>Sanitized, user-presentable error category/message of the last failure (never secrets). After a successful check: null, or a "NotFound" notice when a selected folder does not exist on the server.</summary>
    public string? LastError { get; init; }

    public int ConsecutiveFailures { get; init; }
}
