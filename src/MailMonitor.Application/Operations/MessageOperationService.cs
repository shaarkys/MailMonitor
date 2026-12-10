using MailMonitor.Application.Abstractions;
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
/// </summary>
public sealed partial class MessageOperationService : IMessageOperationService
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
    }

    /// <summary>Error codes of operations that reached the provider but did not complete.</summary>
    public static class FailureCodes
    {
        public const string Cancelled = "Cancelled";
        public const string NoOutcomeReported = "NoOutcomeReported";
        public const string Unexpected = "Unexpected";
    }

    private readonly IAccountService _accountService;
    private readonly IMailProviderRegistry _providers;
    private readonly IMailboxCache _cache;
    private readonly ILogger<MessageOperationService> _logger;

    public MessageOperationService(
        IAccountService accountService,
        IMailProviderRegistry providers,
        IMailboxCache cache,
        ILogger<MessageOperationService> logger)
    {
        ArgumentNullException.ThrowIfNull(accountService);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(logger);
        _accountService = accountService;
        _providers = providers;
        _cache = cache;
        _logger = logger;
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
        var confirmed = 0;
        var failed = 0;
        var ambiguous = 0;
        foreach (var outcome in outcomes)
        {
            switch (outcome.State)
            {
                case OperationState.Confirmed: confirmed++; break;
                case OperationState.Ambiguous: ambiguous++; break;
                default: failed++; break;
            }
        }

        LogCompleted(_logger, request.OperationId, request.AccountId, request.Kind, confirmed, failed, ambiguous);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Operation {OperationId} ({Kind}) on account {AccountId} finished: {Confirmed} confirmed, {Failed} failed, {Ambiguous} ambiguous.")]
    private static partial void LogCompleted(ILogger logger, Guid operationId, AccountId accountId, MessageOperationKind kind, int confirmed, int failed, int ambiguous);
}
