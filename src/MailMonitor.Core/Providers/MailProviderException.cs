namespace MailMonitor.Core.Providers;

/// <summary>Sanitized failure categories shared by all providers (used for status, backoff and UI).</summary>
public enum ProviderErrorCategory
{
    Unknown = 0,

    /// <summary>DNS, connect, reset or timeout. Retried with backoff.</summary>
    Network = 1,

    /// <summary>Certificate/hostname validation failure or TLS not offered. Never retried silently.</summary>
    TlsFailure = 2,

    /// <summary>Wrong password, expired/revoked token: user interaction required.</summary>
    AuthenticationFailed = 3,

    /// <summary>Blocked by provider or organizational policy (Conditional Access, protocol disabled, consent).</summary>
    PolicyBlocked = 4,

    /// <summary>Rate limited; see <see cref="MailProviderException.RetryAfter"/>.</summary>
    Throttled = 5,

    /// <summary>Unexpected server response or protocol violation.</summary>
    Protocol = 6,

    NotFound = 7,

    /// <summary>The operation is not supported by this provider/server.</summary>
    NotSupported = 8,

    /// <summary>A configured size/time/depth limit was exceeded.</summary>
    LimitExceeded = 9,

    /// <summary>Credentials could not be loaded because the secret store is unavailable or locked.</summary>
    CredentialStoreUnavailable = 10,

    /// <summary>Provider configuration is invalid (e.g. missing OAuth registration).</summary>
    Configuration = 11,
}

/// <summary>
/// Provider failure. Messages must be safe to log and display: never include passwords, tokens,
/// authorization headers or message content.
/// </summary>
public sealed class MailProviderException : Exception
{
    public MailProviderException(ProviderErrorCategory category, string message, Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        Category = category;
        RetryAfter = retryAfter;
    }

    public MailProviderException() : this(ProviderErrorCategory.Unknown, "Provider error.") { }

    public MailProviderException(string message) : this(ProviderErrorCategory.Unknown, message) { }

    public MailProviderException(string message, Exception innerException) : this(ProviderErrorCategory.Unknown, message, innerException) { }

    public ProviderErrorCategory Category { get; }

    public TimeSpan? RetryAfter { get; }

    /// <summary>True when an automatic retry (with backoff) is appropriate.</summary>
    public bool IsTransient => Category is ProviderErrorCategory.Network or ProviderErrorCategory.Throttled;
}
