using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Providers;

/// <summary>Result of an explicit connection/authentication test.</summary>
public sealed record ConnectionTestResult(
    bool Success,
    ProviderCapabilities Capabilities,
    ProviderErrorCategory? ErrorCategory = null,
    string? Detail = null);

/// <summary>
/// Mailbox access for one account. One instance per account; implementations serialize use of
/// their protocol connections internally (MailKit clients are not thread-safe), so callers may
/// invoke members concurrently. Connections are opened lazily and closed by <see cref="IAsyncDisposable.DisposeAsync"/>
/// or <see cref="DisconnectAsync"/>.
/// All members honour cancellation and use bounded timeouts. Failures are reported as
/// <see cref="MailProviderException"/> with a sanitized category.
/// </summary>
public interface IMailProvider : IAsyncDisposable
{
    AccountId AccountId { get; }

    /// <summary>Capabilities known so far; may become more precise after the first connection.</summary>
    ProviderCapabilities Capabilities { get; }

    /// <summary>Connects, authenticates and reports capabilities without changing mailbox state.</summary>
    Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken);

    /// <summary>Closes open connections. For POP3 this does not commit pending deletions (no QUIT on abort).</summary>
    Task DisconnectAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken);

    /// <summary>Performs one synchronization step for one scope. See <see cref="SyncResult"/>.</summary>
    Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken);

    /// <summary>Retrieves the complete header block of a message (no body).</summary>
    Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken);

    /// <summary>
    /// Downloads the raw RFC 5322 message into <paramref name="destination"/>, aborting with
    /// <see cref="ProviderErrorCategory.LimitExceeded"/> if it exceeds <paramref name="maxBytes"/>.
    /// Used for explicit preview and .eml export only, never during background monitoring.
    /// </summary>
    Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken);

    /// <summary>
    /// Executes a write operation. Must report per-message outcomes truthfully: Confirmed only after
    /// server confirmation, Ambiguous when the outcome is unknown. Must not retry destructive requests
    /// whose earlier outcome is unknown.
    /// </summary>
    Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken);
}

/// <summary>Creates provider instances for the protocols it supports.</summary>
public interface IMailProviderFactory
{
    bool Supports(MailProtocol protocol);

    /// <summary>Static capabilities expected before connecting (used to build the UI before first sync).</summary>
    ProviderCapabilities GetExpectedCapabilities(AccountSettings account);

    IMailProvider Create(AccountSettings account);
}
