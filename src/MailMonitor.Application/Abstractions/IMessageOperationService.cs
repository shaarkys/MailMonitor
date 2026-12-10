using MailMonitor.Core.Providers;

namespace MailMonitor.Application.Abstractions;

/// <summary>
/// Executes user- or rule-initiated write operations with local safety guards: read-only accounts
/// and missing capabilities are rejected before contacting the server, every message key must belong
/// to the request's account, and each outcome (pending/confirmed/failed/ambiguous) is recorded in
/// the cache without removing messages whose remote operation did not succeed.
/// </summary>
public interface IMessageOperationService
{
    Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Owns the live provider instance of each account. Instances are shared and handed out as leases
/// (<see cref="MailProviderLease"/>): an instance is never disposed while a lease on it is open, so a running sync
/// cycle, operation, preview download or capability check cannot have its provider disposed underneath it.
/// </summary>
public interface IMailProviderRegistry
{
    /// <summary>
    /// Leases the account's provider, creating it on first use. The instance is reused while the connection-relevant
    /// settings (<c>AccountConnectionSettings.AreEquivalent</c>) match; when <paramref name="account"/> carries different
    /// connection settings, the caller gets a new instance built from the settings it passed, and the outdated one is
    /// retired: it is no longer handed out and is disposed after its last open lease is disposed. The caller must
    /// dispose the returned lease when it no longer uses the provider.
    /// </summary>
    /// <exception cref="Core.Providers.MailProviderException">No factory supports the account's protocol (category Configuration).</exception>
    /// <exception cref="ObjectDisposedException">The registry was disposed.</exception>
    MailProviderLease AcquireProvider(Core.Accounts.AccountSettings account);

    /// <summary>
    /// Forgets the account's provider (after account changes or removal). If no lease on it is open, it is disposed
    /// before the returned task completes; otherwise disposal is deferred until its last lease is disposed and the
    /// task completes immediately. A later <see cref="AcquireProvider"/> creates a new instance.
    /// </summary>
    Task ReleaseAsync(Core.Accounts.AccountId accountId);
}
