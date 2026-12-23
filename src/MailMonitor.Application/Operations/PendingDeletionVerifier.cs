using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Operations;

/// <summary>A deferred (<see cref="OperationState.Pending"/>) deletion was resolved by a later synchronization.</summary>
public sealed class PendingOperationResolvedEventArgs : EventArgs
{
    public required AccountId AccountId { get; init; }

    /// <summary>The final outcome: <see cref="OperationState.Confirmed"/> or <see cref="OperationState.Failed"/>.</summary>
    public required MessageOperationOutcome Outcome { get; init; }
}

/// <summary>
/// Resolves permanent deletions that a provider reported as <see cref="OperationState.Pending"/> (POP3: the verifying
/// login after <c>QUIT</c> is forbidden by <c>LOGIN-DELAY</c>, docs/providers/imap-pop3.md §6.4) from the account's
/// next successful synchronizations, without another login (provider-contract.md §5 rule 2):
/// <list type="bullet">
/// <item>The message is gone from the cache (a complete listing no longer contained it) → <see cref="OperationState.Confirmed"/>.</item>
/// <item>The message is still cached after <see cref="RequiredObservations"/> successful cycles that completed after the
/// deletion was reported → <see cref="OperationState.Failed"/> with an explanation. Two cycles are required because the
/// first one may have listed the mailbox before the deleting session's <c>QUIT</c> (cycles of one account never overlap,
/// so the second one started after the first finished).</item>
/// <item>The cached operation state changed in the meantime (the user retried, another operation) → no longer tracked.</item>
/// </list>
/// The pending state is persisted by the cache (<see cref="LocalMessageState.LastOperationState"/>), so after a restart
/// pending deletions of POP3 accounts are picked up again from the cache on that account's first successful cycle.
/// Destructive operations are never repeated here.
/// </summary>
internal sealed partial class PendingDeletionVerifier : IDisposable
{
    /// <summary>Successful cycles in which the message must still be present before the deletion is reported as failed.</summary>
    internal const int RequiredObservations = 2;

    /// <summary>Upper bound of tracked deletions per account; further ones stay Pending in the cache (adopted after restart).</summary>
    internal const int MaxTrackedPerAccount = 10_000;

    /// <summary>Page size and page bound when pending deletions are adopted from the cache.</summary>
    internal const int AdoptionPageSize = 1000;
    internal const int MaxAdoptionPages = 100;

    internal const string NotDeletedCode = "DeletionNotApplied";
    internal const string NotDeletedDetail =
        "The message is still on the server after the deletion was sent: the server did not delete it. You can try again.";
    internal const string ConfirmedDetail = "The message is no longer on the server.";

    private readonly ISyncCoordinator _coordinator;
    private readonly IAccountService _accountService;
    private readonly IMailboxCache _cache;
    private readonly ILogger _logger;
    private readonly Action<PendingOperationResolvedEventArgs> _onResolved;
    private readonly Lock _gate = new();
    private readonly Dictionary<AccountId, Dictionary<MessageKey, int>> _tracked = [];
    private readonly HashSet<AccountId> _adopted = [];
    private readonly CancellationTokenSource _disposal = new();
    private Task _tail = Task.CompletedTask;
    private bool _disposed;

    public PendingDeletionVerifier(
        ISyncCoordinator coordinator,
        IAccountService accountService,
        IMailboxCache cache,
        ILogger logger,
        Action<PendingOperationResolvedEventArgs> onResolved)
    {
        _coordinator = coordinator;
        _accountService = accountService;
        _cache = cache;
        _logger = logger;
        _onResolved = onResolved;
        _coordinator.SyncCompleted += OnSyncCompleted;
    }

    /// <summary>Number of deletions currently awaiting verification (tests and diagnostics).</summary>
    internal int TrackedCount
    {
        get { lock (_gate) { return _tracked.Values.Sum(t => t.Count); } }
    }

    /// <summary>Starts (or restarts) verification of deletions the provider reported as pending.</summary>
    public void Track(AccountId accountId, IEnumerable<MessageKey> keys)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_tracked.TryGetValue(accountId, out var entries))
            {
                entries = [];
                _tracked[accountId] = entries;
            }

            var dropped = 0;
            foreach (var key in keys)
            {
                if (entries.Count >= MaxTrackedPerAccount && !entries.ContainsKey(key))
                {
                    dropped++;
                    continue;
                }

                // A new deletion attempt starts counting again.
                entries[key] = 0;
            }

            if (dropped > 0)
            {
                LogTrackingLimit(_logger, accountId, dropped);
            }
        }
    }

    /// <summary>
    /// Forgets the deletions of an account whose cached mailbox was reset: they belong to another mailbox, and their absence
    /// from the new one says nothing about whether the old server deleted them.
    /// </summary>
    public void Forget(AccountId accountId)
    {
        lock (_gate)
        {
            _tracked.Remove(accountId);
        }
    }

    /// <summary>Completes when every verification queued so far has finished (tests).</summary>
    internal Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return _tail;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _coordinator.SyncCompleted -= OnSyncCompleted;
        _disposal.Cancel();
        _disposal.Dispose();
    }

    private void OnSyncCompleted(object? sender, SyncCompletedEventArgs e)
    {
        if (e is not { Success: true })
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Serialized: one verification at a time, in the order the cycles completed. Never blocks the coordinator.
            var previous = _tail;
            var token = _disposal.Token;
            _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await VerifyAccountAsync(e.AccountId, token).ConfigureAwait(false);
            }, CancellationToken.None);
        }
    }

    private async Task VerifyAccountAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        try
        {
            await AdoptFromCacheAsync(accountId, cancellationToken).ConfigureAwait(false);

            List<KeyValuePair<MessageKey, int>> snapshot;
            lock (_gate)
            {
                if (!_tracked.TryGetValue(accountId, out var entries) || entries.Count == 0)
                {
                    return;
                }

                snapshot = [.. entries];
            }

            var confirmed = new List<MessageKey>();
            var failed = new List<MessageKey>();
            var superseded = new List<MessageKey>();
            var observed = new List<MessageKey>();
            foreach (var (key, observations) in snapshot)
            {
                var cached = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
                if (cached is null)
                {
                    confirmed.Add(key);
                }
                else if (cached.Local.LastOperationState != OperationState.Pending
                    || cached.Local.LastOperationKind != MessageOperationKind.DeletePermanently)
                {
                    superseded.Add(key);
                }
                else if (observations + 1 >= RequiredObservations)
                {
                    failed.Add(key);
                }
                else
                {
                    observed.Add(key);
                }
            }

            // Not cancellable: the outcome is known and the cache must reflect it.
            if (confirmed.Count > 0)
            {
                await _cache.RecordOperationStateAsync(confirmed, MessageOperationKind.DeletePermanently, OperationState.Confirmed, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            if (failed.Count > 0)
            {
                await _cache.RecordOperationStateAsync(failed, MessageOperationKind.DeletePermanently, OperationState.Failed, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (_tracked.TryGetValue(accountId, out var entries))
                {
                    foreach (var key in confirmed.Concat(failed).Concat(superseded))
                    {
                        entries.Remove(key);
                    }

                    foreach (var key in observed)
                    {
                        if (entries.TryGetValue(key, out var count))
                        {
                            entries[key] = count + 1;
                        }
                    }

                    if (entries.Count == 0)
                    {
                        _tracked.Remove(accountId);
                    }
                }
            }

            if (confirmed.Count > 0 || failed.Count > 0 || superseded.Count > 0)
            {
                LogResolved(_logger, accountId, confirmed.Count, failed.Count, superseded.Count);
            }

            foreach (var key in confirmed)
            {
                _onResolved(new PendingOperationResolvedEventArgs
                {
                    AccountId = accountId,
                    Outcome = new MessageOperationOutcome(key, OperationState.Confirmed, null, ConfirmedDetail),
                });
            }

            foreach (var key in failed)
            {
                _onResolved(new PendingOperationResolvedEventArgs
                {
                    AccountId = accountId,
                    Outcome = new MessageOperationOutcome(key, OperationState.Failed, NotDeletedCode, NotDeletedDetail),
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down; the pending state stays in the cache and is adopted again after a restart.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing is counted for this cycle; the next successful cycle tries again.
            LogVerificationFailed(_logger, accountId, ex);
        }
    }

    /// <summary>
    /// Once per account and process: picks up POP3 deletions left <see cref="OperationState.Pending"/> in the cache by an
    /// earlier run (or by a run that ended while the deletion was in progress).
    /// </summary>
    private async Task AdoptFromCacheAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_adopted.Contains(accountId))
            {
                return;
            }
        }

        var accounts = await _accountService.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(a => a.Id == accountId);
        var found = new List<MessageKey>();
        if (account is { Protocol: MailProtocol.Pop3 })
        {
            for (var page = 0; page < MaxAdoptionPages; page++)
            {
                var messages = await _cache.QueryAsync(
                    new MessageQuery { Accounts = [accountId], Offset = page * AdoptionPageSize, Limit = AdoptionPageSize },
                    cancellationToken).ConfigureAwait(false);
                found.AddRange(messages
                    .Where(m => m.Local.LastOperationState == OperationState.Pending
                        && m.Local.LastOperationKind == MessageOperationKind.DeletePermanently
                        && m.Summary.Key.AccountId == accountId)
                    .Select(m => m.Summary.Key));
                if (messages.Count < AdoptionPageSize)
                {
                    break;
                }
            }
        }

        lock (_gate)
        {
            if (!_adopted.Add(accountId))
            {
                return;
            }

            if (found.Count == 0)
            {
                return;
            }

            if (!_tracked.TryGetValue(accountId, out var entries))
            {
                entries = [];
                _tracked[accountId] = entries;
            }

            var adopted = 0;
            foreach (var key in found)
            {
                // Deletions tracked in this process keep their count.
                if (entries.Count < MaxTrackedPerAccount && entries.TryAdd(key, 0))
                {
                    adopted++;
                }
            }

            if (adopted > 0)
            {
                LogAdopted(_logger, accountId, adopted);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: pending deletions resolved by synchronization: {Confirmed} confirmed, {Failed} not deleted by the server, {Superseded} superseded by a later operation.")]
    private static partial void LogResolved(ILogger logger, AccountId accountId, int confirmed, int failed, int superseded);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: {Count} pending deletion(s) from an earlier run are verified by the next synchronizations.")]
    private static partial void LogAdopted(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: verifying pending deletions failed; retried after the next successful synchronization.")]
    private static partial void LogVerificationFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: {Count} pending deletion(s) exceed the verification limit; they stay pending.")]
    private static partial void LogTrackingLimit(ILogger logger, AccountId accountId, int count);
}
