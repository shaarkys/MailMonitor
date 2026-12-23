using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Internal;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Operations;

/// <summary>
/// Executes write operations with local guards. Nothing is sent to the server unless every guard
/// passes; outcomes are recorded in the cache and messages are never removed locally here (the next
/// synchronization reflects the authoritative server state). Destructive operations are never retried.
/// A permanent deletion the provider reports as <see cref="OperationState.Pending"/> (POP3 with LOGIN-DELAY) stays
/// Pending and is resolved by the account's next successful synchronizations (<see cref="PendingOperationResolved"/>);
/// other unfinished outcomes are recorded as Ambiguous (destructive) or Failed.
/// </summary>
public sealed partial class MessageOperationService : IMessageOperationService, IDisposable
{
    /// <summary>Error codes of locally rejected operations (stable, for UI mapping).</summary>
    public static class RejectionCodes
    {
        public const string EmptyRequest = "EmptyRequest";
        public const string CrossAccount = "CrossAccount";
        public const string AccountNotFound = "AccountNotFound";
        public const string AccountDisabled = "AccountDisabled";
        public const string ReadOnly = "ReadOnly";
        public const string UnsupportedOperation = "UnsupportedOperation";
        public const string CapabilityMissing = "CapabilityMissing";
        public const string TargetFolderRequired = "TargetFolderRequired";
        public const string ProviderUnavailable = "ProviderUnavailable";

        /// <summary>The account was switched to another mailbox and the message belongs to the previous one.</summary>
        public const string MailboxChanged = "MailboxChanged";
    }

    /// <summary>Error codes of operations that reached the provider but did not complete.</summary>
    public static class FailureCodes
    {
        public const string Cancelled = "Cancelled";
        public const string NoOutcomeReported = "NoOutcomeReported";
        public const string Unexpected = "Unexpected";

        /// <summary>A deferred permanent deletion found the message still on the server.</summary>
        public const string DeletionNotApplied = PendingDeletionVerifier.NotDeletedCode;
    }

    private readonly IAccountService _accountService;
    private readonly IMailProviderRegistry _providers;
    private readonly IMailboxCache _cache;
    private readonly ILogger<MessageOperationService> _logger;
    private readonly PendingDeletionVerifier _pendingDeletions;
    private readonly AccountSyncGate? _syncGate;

    /// <param name="syncCoordinator">Source of the synchronization cycles that resolve pending deletions.</param>
    /// <param name="syncGate">Reports accounts that were switched to another mailbox (shared with the account service).</param>
    public MessageOperationService(
        IAccountService accountService,
        IMailProviderRegistry providers,
        IMailboxCache cache,
        ISyncCoordinator syncCoordinator,
        ILogger<MessageOperationService> logger,
        AccountSyncGate? syncGate = null)
    {
        ArgumentNullException.ThrowIfNull(accountService);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(syncCoordinator);
        ArgumentNullException.ThrowIfNull(logger);
        _accountService = accountService;
        _providers = providers;
        _cache = cache;
        _logger = logger;
        _pendingDeletions = new PendingDeletionVerifier(syncCoordinator, accountService, cache, logger,
            args => SafeEventInvoker.Raise(PendingOperationResolved, this, args, _logger, nameof(PendingOperationResolved)));
        _syncGate = syncGate;
        if (_syncGate is not null)
        {
            _syncGate.MailboxReset += _pendingDeletions.Forget;
        }
    }

    /// <summary>
    /// Raised (on a background thread) when a synchronization resolved a deletion that was reported as
    /// <see cref="OperationState.Pending"/>: <see cref="OperationState.Confirmed"/> when the message is gone,
    /// <see cref="OperationState.Failed"/> (<see cref="FailureCodes.DeletionNotApplied"/>) when it is still on the server.
    /// The cache already holds the new state when the event is raised.
    /// </summary>
    public event EventHandler<PendingOperationResolvedEventArgs>? PendingOperationResolved;

    /// <summary>Completes when the pending-deletion verifications queued so far have finished (tests).</summary>
    internal Task WhenPendingVerificationIdleAsync() => _pendingDeletions.WhenIdleAsync();

    internal int PendingVerificationCount => _pendingDeletions.TrackedCount;

    public void Dispose()
    {
        if (_syncGate is not null)
        {
            _syncGate.MailboxReset -= _pendingDeletions.Forget;
        }

        _pendingDeletions.Dispose();
    }

    public async Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<MessageKey> keys = request.Messages is null ? [] : [.. request.Messages.Distinct()];

        if (keys.Count == 0)
        {
            LogRejected(_logger, request.OperationId, request.AccountId, request.Kind, RejectionCodes.EmptyRequest);
            return new MessageOperationResult(request.OperationId, []);
        }

        if (keys.Any(k => k.AccountId != request.AccountId))
        {
            LogCrossAccountRejected(_logger, request.OperationId, request.AccountId, request.Kind);
            return Reject(request, keys, RejectionCodes.CrossAccount, "Messages of other accounts cannot be part of this operation.");
        }

        if (!Enum.IsDefined(request.Kind))
        {
            return Reject(request, keys, RejectionCodes.UnsupportedOperation, "The operation is not supported.");
        }

        var accounts = await _accountService.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        var account = accounts.FirstOrDefault(a => a.Id == request.AccountId);
        if (account is null)
        {
            return Reject(request, keys, RejectionCodes.AccountNotFound, "The account does not exist.");
        }

        if (!account.IsEnabled)
        {
            return Reject(request, keys, RejectionCodes.AccountDisabled, "The account is disabled.");
        }

        if (account.AccessMode == AccessMode.ReadOnly)
        {
            return Reject(request, keys, RejectionCodes.ReadOnly, "The account is configured as read-only.");
        }

        if (request.Kind == MessageOperationKind.MoveToFolder && string.IsNullOrWhiteSpace(request.TargetFolderId))
        {
            return Reject(request, keys, RejectionCodes.TargetFolderRequired, "A target folder is required.");
        }

        if (_syncGate is not null && _syncGate.GetVersion(request.AccountId).Mailbox > 0
            && await ContainsUnknownMessageAsync(keys, cancellationToken).ConfigureAwait(false))
        {
            // A request prepared before the account was switched to another mailbox must not act on the new one.
            return Reject(request, keys, RejectionCodes.MailboxChanged, "The account was switched to another mailbox.");
        }

        MailProviderLease lease;
        try
        {
            lease = _providers.AcquireProvider(account);
        }
        catch (MailProviderException ex)
        {
            LogProviderUnavailable(_logger, request.AccountId, ex.Category, ex);
            return Reject(request, keys, RejectionCodes.ProviderUnavailable, ex.Message);
        }

        using (lease)
        {
            if (!lease.Provider.Capabilities.HasFlag(request.Kind.RequiredCapability()))
            {
                return Reject(request, keys, RejectionCodes.CapabilityMissing, "The mailbox does not support this operation.");
            }

            return await ExecuteOnProviderAsync(lease.Provider, request with { Messages = keys }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> ContainsUnknownMessageAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            if (await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false) is null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Categories that guarantee the server did not perform the operation: the request was refused
    /// before or instead of being executed (credentials, policy, TLS, configuration, throttling,
    /// unknown message, unsupported or over a limit). Network, protocol and unknown errors can occur
    /// after the command reached the server; definite per-message rejections are reported by the
    /// provider as outcomes, not as exceptions (see <see cref="IMailProvider.ExecuteAsync"/>).
    /// </summary>
    private static bool FailedBeforeTheServerActed(ProviderErrorCategory category) => category is
        ProviderErrorCategory.TlsFailure
        or ProviderErrorCategory.AuthenticationFailed
        or ProviderErrorCategory.PolicyBlocked
        or ProviderErrorCategory.Throttled
        or ProviderErrorCategory.NotFound
        or ProviderErrorCategory.NotSupported
        or ProviderErrorCategory.LimitExceeded
        or ProviderErrorCategory.CredentialStoreUnavailable
        or ProviderErrorCategory.Configuration;

    private static MessageOperationOutcome UnknownOutcome(MessageKey key, MessageOperationKind kind, string code, string detail) =>
        new(key, kind.IsDestructive() ? OperationState.Ambiguous : OperationState.Failed, code, detail);

    private async Task<MessageOperationResult> ExecuteOnProviderAsync(
        IMailProvider provider,
        MessageOperationRequest request,
        CancellationToken cancellationToken)
    {
        var keys = request.Messages;
        await _cache.RecordOperationStateAsync(keys, request.Kind, OperationState.Pending, cancellationToken).ConfigureAwait(false);
        LogExecuting(_logger, request.OperationId, request.AccountId, request.Kind, keys.Count);

        List<MessageOperationOutcome> outcomes;
        try
        {
            var result = await provider.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            outcomes = ReconcileOutcomes(request, result);
        }
        catch (OperationCanceledException)
        {
            // The request may already have reached the server.
            outcomes = [.. keys.Select(k => UnknownOutcome(k, request.Kind, FailureCodes.Cancelled, "The operation was cancelled."))];
        }
        catch (MailProviderException ex)
        {
            var state = request.Kind.IsDestructive() && !FailedBeforeTheServerActed(ex.Category)
                ? OperationState.Ambiguous
                : OperationState.Failed;
            LogProviderFailed(_logger, request.OperationId, request.AccountId, request.Kind, ex.Category, state, ex);
            outcomes = [.. keys.Select(k => new MessageOperationOutcome(k, state, ex.Category.ToString(), ex.Message))];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unexpected exception (for example a provider disposed concurrently) says nothing about
            // whether the server already acted, so a destructive operation's outcome is unknown.
            LogUnexpectedFailure(_logger, request.OperationId, request.AccountId, request.Kind, ex);
            outcomes = [.. keys.Select(k => UnknownOutcome(k, request.Kind, FailureCodes.Unexpected, "The operation failed unexpectedly."))];
        }

        await RecordOutcomesAsync(request, outcomes).ConfigureAwait(false);
        await ApplyLocalStateAsync(request, outcomes).ConfigureAwait(false);
        var pendingKeys = outcomes.Where(o => o.State == OperationState.Pending).Select(o => o.Key).ToList();
        if (pendingKeys.Count > 0)
        {
            _pendingDeletions.Track(request.AccountId, pendingKeys);
        }

        var confirmed = 0;
        var failed = 0;
        var ambiguous = 0;
        foreach (var outcome in outcomes)
        {
            switch (outcome.State)
            {
                case OperationState.Confirmed: confirmed++; break;
                case OperationState.Ambiguous: ambiguous++; break;
                case OperationState.Pending: break;
                default: failed++; break;
            }
        }

        LogCompleted(_logger, request.OperationId, request.AccountId, request.Kind, confirmed, failed, ambiguous, pendingKeys.Count);
        return new MessageOperationResult(request.OperationId, outcomes);
    }

    /// <summary>Maps provider outcomes onto the requested keys; missing or unfinished outcomes are not trusted.</summary>
    private List<MessageOperationOutcome> ReconcileOutcomes(MessageOperationRequest request, MessageOperationResult result)
    {
        var reported = new Dictionary<MessageKey, MessageOperationOutcome>();
        foreach (var outcome in result.Outcomes ?? [])
        {
            if (request.Messages.Contains(outcome.Key))
            {
                reported[outcome.Key] = outcome;
            }
            else
            {
                LogUnexpectedOutcomeKey(_logger, request.OperationId, request.AccountId);
            }
        }

        var outcomes = new List<MessageOperationOutcome>(request.Messages.Count);
        foreach (var key in request.Messages)
        {
            if (!reported.TryGetValue(key, out var outcome))
            {
                outcomes.Add(UnknownOutcome(key, request.Kind, FailureCodes.NoOutcomeReported, "The server did not report an outcome."));
            }
            else if (outcome.State == OperationState.Pending && request.Kind == MessageOperationKind.DeletePermanently)
            {
                // Sent, confirmation deferred (POP3 LOGIN-DELAY): resolved by the next synchronizations, never retried.
                outcomes.Add(outcome);
            }
            else if (outcome.State == OperationState.Pending)
            {
                outcomes.Add(UnknownOutcome(key, request.Kind, FailureCodes.NoOutcomeReported, "The outcome is not known yet."));
            }
            else
            {
                outcomes.Add(outcome);
            }
        }

        return outcomes;
    }

    private async Task RecordOutcomesAsync(MessageOperationRequest request, List<MessageOperationOutcome> outcomes)
    {
        foreach (var group in outcomes.GroupBy(o => o.State))
        {
            try
            {
                // Not cancellable: the server may already have acted and the cache must reflect it.
                await _cache.RecordOperationStateAsync([.. group.Select(o => o.Key)], request.Kind, group.Key, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecordFailed(_logger, request.OperationId, request.AccountId, group.Key, ex);
            }
        }
    }

    /// <summary>
    /// Keeps the local read and "new" state in step with what the server confirmed: a confirmed Mark read/unread sets the
    /// local read state (the cache shows it before the next synchronization reports it), and a message that was marked
    /// read or moved away (confirmed or pending) is no longer new. Failures are logged; the server state is unaffected.
    /// </summary>
    private async Task ApplyLocalStateAsync(MessageOperationRequest request, List<MessageOperationOutcome> outcomes)
    {
        try
        {
            if (request.Kind is MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread)
            {
                var confirmed = outcomes.Where(o => o.State == OperationState.Confirmed).Select(o => o.Key).ToList();
                if (confirmed.Count > 0)
                {
                    await _cache.SetLocalReadAsync(confirmed, request.Kind == MessageOperationKind.MarkRead, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            if (request.Kind is MessageOperationKind.MoveToTrash or MessageOperationKind.MoveToFolder or MessageOperationKind.ReportSpam
                or MessageOperationKind.Archive or MessageOperationKind.DeletePermanently)
            {
                var handled = outcomes.Where(o => o.State is OperationState.Confirmed or OperationState.Pending).Select(o => o.Key).ToList();
                if (handled.Count > 0)
                {
                    await _cache.ClearNewAsync(handled, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogLocalStateFailed(_logger, request.OperationId, request.AccountId, ex);
        }
    }

    private MessageOperationResult Reject(MessageOperationRequest request, IReadOnlyList<MessageKey> keys, string code, string detail)
    {
        LogRejected(_logger, request.OperationId, request.AccountId, request.Kind, code);
        return new MessageOperationResult(
            request.OperationId,
            [.. keys.Select(k => new MessageOperationOutcome(k, OperationState.Rejected, code, detail))]);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Operation {OperationId} ({Kind}) on account {AccountId} rejected locally: {Code}.")]
    private static partial void LogRejected(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operation {OperationId} ({Kind}) on account {AccountId} rejected: it contains messages of another account.")]
    private static partial void LogCrossAccountRejected(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No mail provider is available for account {AccountId} ({Category}).")]
    private static partial void LogProviderUnavailable(ILogger logger, AccountId accountId, ProviderErrorCategory category, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Executing operation {OperationId} ({Kind}) on {Count} message(s) of account {AccountId}.")]
    private static partial void LogExecuting(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operation {OperationId} ({Kind}) on account {AccountId} failed ({Category}); recorded as {State}.")]
    private static partial void LogProviderFailed(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, ProviderErrorCategory category, OperationState state, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Operation {OperationId} ({Kind}) on account {AccountId} failed unexpectedly.")]
    private static partial void LogUnexpectedFailure(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider reported an outcome for a message that was not part of operation {OperationId} (account {AccountId}); ignored.")]
    private static partial void LogUnexpectedOutcomeKey(ILogger logger, Guid operationId, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording state {State} of operation {OperationId} (account {AccountId}) in the cache failed.")]
    private static partial void LogRecordFailed(ILogger logger, Guid operationId, AccountId accountId, OperationState state, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Updating the local read/new state after operation {OperationId} (account {AccountId}) failed.")]
    private static partial void LogLocalStateFailed(ILogger logger, Guid operationId, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operation {OperationId} ({Kind}) on account {AccountId} finished: {Confirmed} confirmed, {Failed} failed, {Ambiguous} ambiguous, {Pending} pending verification.")]
    private static partial void LogCompleted(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, int confirmed, int failed, int ambiguous, int pending);
}
