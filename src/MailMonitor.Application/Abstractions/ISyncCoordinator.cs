using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Abstractions;

public sealed class SyncCompletedEventArgs : EventArgs
{
    public required AccountId AccountId { get; init; }

    public required bool Success { get; init; }

    /// <summary>Messages seen for the first time in this cycle (not necessarily unread).</summary>
    public IReadOnlyList<MessageKey> NewlyDiscovered { get; init; } = [];

    /// <summary>
    /// The subset of <see cref="NewlyDiscovered"/> that came from a scope's initial listing (existing
    /// mailbox content, not new mail). Initial-ness is tracked per scope and persisted, so it also
    /// covers listings that span several pages or cycles, folders added later, and cycles that failed
    /// or were cancelled part-way.
    /// </summary>
    public IReadOnlyList<MessageKey> DiscoveredByInitialSync { get; init; } = [];

    /// <summary>True when at least one scope of the account was in its initial listing during this cycle.</summary>
    public bool WasInitialSync { get; init; }

    /// <summary>
    /// The account was switched to another server or user name and its mailbox is being listed again. The user knows about
    /// that, so <see cref="DiscoveredByInitialSync"/> is not announced even when initial synchronizations are. Kept in memory
    /// until a cycle listed the mailbox completely; a restart before that ends it.
    /// </summary>
    public bool IsListingAfterReset { get; init; }

    /// <summary>Sanitized error of a failed cycle; null on success and for a cancelled cycle.</summary>
    public string? Error { get; init; }
}

public sealed class AccountStatusChangedEventArgs : EventArgs
{
    public required AccountRuntimeStatus Status { get; init; }
}

/// <summary>
/// Background monitoring: one independent worker per enabled account, bounded concurrency, no
/// overlapping jobs per account, exponential backoff with jitter, Retry-After support.
/// Registered as a hosted service; also usable directly for manual refreshes.
/// </summary>
public interface ISyncCoordinator
{
    event EventHandler<SyncCompletedEventArgs>? SyncCompleted;

    event EventHandler<AccountStatusChangedEventArgs>? StatusChanged;

    bool IsPaused { get; }

    void Pause();

    void Resume();

    /// <summary>
    /// Synchronizes one account now (or every enabled account when null) and waits for completion.
    /// <see cref="SyncCompleted"/> is raised for every finished cycle, and also for a failed or
    /// cancelled cycle that had already committed newly discovered messages.
    /// </summary>
    Task RefreshAsync(AccountId? accountId, CancellationToken cancellationToken);

    /// <summary>Re-reads the account list (call after configuration changes).</summary>
    Task ReloadAccountsAsync(CancellationToken cancellationToken);
}
