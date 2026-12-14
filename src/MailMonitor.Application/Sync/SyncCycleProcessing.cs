using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Sync;

/// <summary>What one finished synchronization cycle of one account committed to the cache.</summary>
public sealed record SyncCycleReport
{
    public required AccountId AccountId { get; init; }

    /// <summary>True when the cycle completed; false when it failed after committing some changes.</summary>
    public required bool Success { get; init; }

    /// <summary>Messages seen for the first time in this cycle.</summary>
    public IReadOnlyList<MessageKey> NewlyDiscovered { get; init; } = [];

    /// <summary>Subset of <see cref="NewlyDiscovered"/> that came from a scope's initial listing.</summary>
    public IReadOnlyList<MessageKey> DiscoveredByInitialSync { get; init; } = [];

    /// <summary>Already cached messages whose metadata the server reported again (bounded; may be truncated).</summary>
    public IReadOnlyList<MessageKey> Changed { get; init; } = [];
}

/// <summary>
/// Work that must run after a cycle's changes are committed and before <c>ISyncCoordinator.SyncCompleted</c> is raised
/// for it (rules run before notifications). Called after the account's cycle gate is released, so a processor may
/// execute message operations. Exceptions are logged and do not affect the cycle; cancellation of the cycle token stops
/// the processor and the event is still raised. A cancelled cycle that already committed new messages is reported with
/// <see cref="SyncCycleReport.Success"/> = false and the already cancelled token, so a processor can record (without
/// awaiting) what it must do later.
/// </summary>
public interface ISyncCycleProcessor
{
    Task ProcessCycleAsync(SyncCycleReport report, CancellationToken cancellationToken);
}

/// <summary>Registration point for <see cref="ISyncCycleProcessor"/>s (implemented by the sync coordinator).</summary>
public interface ISyncCycleProcessorRegistry
{
    /// <summary>Adds a processor; disposing the returned registration removes it again.</summary>
    IDisposable AddCycleProcessor(ISyncCycleProcessor processor);
}
