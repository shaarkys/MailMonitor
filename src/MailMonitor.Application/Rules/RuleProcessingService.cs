using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Internal;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Rules;

/// <summary>
/// Default <see cref="IRuleProcessingService"/>. Registered as a hosted service: on start it attaches to the sync
/// coordinator as an <see cref="ISyncCycleProcessor"/> (so rules run after a cycle's changes are committed and before
/// <c>SyncCompleted</c> is raised) and schedules a recomputation of outdated annotations.
/// </summary>
/// <remarks>
/// Safeguards for server actions, in order: the run must allow server actions (successful cycle or explicit request),
/// the rule must be <see cref="RuleExecutionMode.Active"/>, the evaluator must have kept the action (destructive actions
/// need <see cref="MailRule.DestructiveActionsAuthorized"/>, no Protect, at most one destructive action per message), the
/// account must be <see cref="AccessMode.Manage"/>, the per-run destructive maximum
/// (<see cref="GeneralSettings.MaxDestructiveRuleActionsPerRun"/>) must not be reached, and the executed-action ledger
/// must not already contain the (rule definition, message, action) triple, neither for the provider key nor for the
/// message's content identity (Message-ID, sender and subject; it survives a move back from the trash and a server
/// UIDVALIDITY reset). The ledger entry is written before the operation is sent: after a crash an action is missed
/// rather than repeated. Execution goes through <see cref="IMessageOperationService"/> (capability checks, POP3
/// semantics, never expunging unrelated messages). Disabled accounts are evaluated locally only: no body downloads and
/// no server actions.
/// </remarks>
public sealed partial class RuleProcessingService : IRuleProcessingService, ISyncCycleProcessor, IHostedService, IDisposable
{
    /// <summary>Messages evaluated per batch (annotation reads and writes are batched).</summary>
    internal const int BatchSize = 200;

    /// <summary>Upper bound of messages per cycle report or ensure request.</summary>
    internal const int MaxMessagesPerRun = 5000;

    /// <summary>Upper bound of keys remembered per account from failed cycles for the next successful cycle.</summary>
    internal const int MaxDeferredPerAccount = 1000;

    /// <summary>Upper bound of history entries written per run (the store's retention bounds the total).</summary>
    internal const int MaxHistoryEntriesPerRun = 2000;

    internal const int MaxDestructiveActionsLimit = 1000;

    /// <summary>
    /// Regular-expression timeouts of one rule after which the rule is suspended for the rest of the run (treated as not
    /// matching, like any condition that timed out), so a catastrophic pattern costs a bounded time per run.
    /// </summary>
    internal const int MaxRegexTimeoutsPerRule = 3;

    /// <summary>Prefix of the synthetic ledger message ID of a content identity (a control character never occurs in provider IDs).</summary>
    internal const string ContentIdentityPrefix = "\u0001content:";

    private const int MaxRuleNameLength = 200;
    private const int MaxSoundNameLength = 64;

    private readonly IConfigurationStore _configurationStore;
    private readonly IMailboxCache _cache;
    private readonly IRuleAnnotationStore _annotations;
    private readonly IRuleHistoryStore _history;
    private readonly IRuleActionLedger _ledger;
    private readonly IMessageOperationService _operations;
    private readonly IMailProviderRegistry _providers;
    private readonly IRuleEvaluator _evaluator;
    private readonly ISyncCycleProcessorRegistry _cycles;
    private readonly IAccountService? _accountService;
    private readonly IMessageBodyTextExtractor? _bodyExtractor;
    private readonly TimeProvider _time;
    private readonly ILogger<RuleProcessingService> _logger;
    private readonly RuleBodyCache _bodyCache = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<AccountId, HashSet<MessageKey>> _deferred = [];

    private IDisposable? _registration;
    private bool _accountsSubscribed;
    private Task _recomputeTask = Task.CompletedTask;
    private bool _recomputeRunning;
    private bool _recomputePending;
    private bool _disposed;
    private string? _lastRuleSetHash;

    public RuleProcessingService(
        IConfigurationStore configurationStore,
        IMailboxCache cache,
        IRuleAnnotationStore annotations,
        IRuleHistoryStore history,
        IRuleActionLedger ledger,
        IMessageOperationService operations,
        IMailProviderRegistry providers,
        IRuleEvaluator evaluator,
        ISyncCycleProcessorRegistry cycles,
        IEnumerable<IMessageBodyTextExtractor> bodyExtractors,
        TimeProvider timeProvider,
        ILogger<RuleProcessingService> logger,
        IAccountService? accountService = null)
    {
        ArgumentNullException.ThrowIfNull(configurationStore);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(annotations);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(evaluator);
        ArgumentNullException.ThrowIfNull(cycles);
        ArgumentNullException.ThrowIfNull(bodyExtractors);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _configurationStore = configurationStore;
        _cache = cache;
        _annotations = annotations;
        _history = history;
        _ledger = ledger;
        _operations = operations;
        _providers = providers;
        _evaluator = evaluator;
        _cycles = cycles;
        _accountService = accountService;
        _bodyExtractor = bodyExtractors.LastOrDefault();
        _time = timeProvider;
        _logger = logger;
    }

    public event EventHandler<RuleAnnotationsChangedEventArgs>? AnnotationsChanged;

    /// <summary>Completes when the currently scheduled recomputation (if any) has finished (tests).</summary>
    internal Task WhenRecomputeIdleAsync()
    {
        lock (_gate)
        {
            return _recomputeTask;
        }
    }

    internal int CachedBodyCount => _bodyCache.Count;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _registration ??= _cycles.AddCycleProcessor(this);
            if (_accountService is not null && !_accountsSubscribed)
            {
                // Account renames and rule assignments change the evaluation inputs (see RuleFingerprint.ComputeEvaluationInputs).
                _accountService.AccountsChanged += OnAccountsChanged;
                _accountsSubscribed = true;
            }
        }

        RequestRecompute();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task recompute;
        lock (_gate)
        {
            _registration?.Dispose();
            _registration = null;
            UnsubscribeAccounts();
            recompute = _recomputeTask;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await recompute.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown: the recomputation loop observed the cancellation, or the host stopped waiting.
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
            _registration?.Dispose();
            _registration = null;
            UnsubscribeAccounts();
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
        _bodyCache.Clear();
    }

    /// <inheritdoc />
    public async Task ProcessCycleAsync(SyncCycleReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var newKeys = report.NewlyDiscovered.Where(k => k.AccountId == report.AccountId).ToHashSet();
        var keys = new List<MessageKey>(newKeys);
        keys.AddRange(report.Changed.Where(k => k.AccountId == report.AccountId && !newKeys.Contains(k)));

        if (!report.Success)
        {
            // The provider just failed (or the cycle was cancelled): server actions run after the next successful cycle.
            // The deferral happens first, also when the token is already cancelled (a cancelled cycle reports its
            // committed messages this way).
            Defer(report.AccountId, newKeys);
            if (keys.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Annotate locally now (notifications need it), without downloading bodies from the provider that just failed.
            await ProcessAccountAsync(report.AccountId, Bound(keys), [], serverActions: false, allowBodyFetch: false, state: null, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // Detects rule or account changes made outside the rules window (import, another writer) once per cycle.
        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        NoteRuleSet(EvaluationHash(configuration));

        var taken = TakeDeferred(report.AccountId);
        foreach (var deferred in taken)
        {
            if (newKeys.Add(deferred))
            {
                keys.Add(deferred);
            }
        }

        if (keys.Count == 0)
        {
            return;
        }

        RuleRunSummary summary;
        try
        {
            summary = await ProcessAccountAsync(report.AccountId, Bound(keys), newKeys, serverActions: true, allowBodyFetch: true, state: null, cancellationToken, configuration: configuration)
                .ConfigureAwait(false);
        }
        catch
        {
            // The taken keys must not be lost when processing fails or is cancelled. Re-running them is safe: the
            // once-only action ledger prevents an already executed action from running again.
            Defer(report.AccountId, taken);
            throw;
        }

        LogCycleProcessed(_logger, report.AccountId, summary.MessagesEvaluated, summary.ActionsExecuted, summary.ActionsSimulated,
            summary.ActionsSkipped, summary.ActionsFailed, summary.Warnings.Count);
    }

    /// <inheritdoc />
    public async Task<RuleRunSummary> RunAsync(RuleRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<MessageKey> keys = request.Messages.Count > 0
            ? [.. request.Messages.Where(k => k.AccountId == request.AccountId).Distinct().Take(RuleRunRequest.MaxMessages)]
            : [.. (await _cache.QueryAsync(
                    new MessageQuery { Accounts = [request.AccountId], Limit = RuleRunRequest.MaxMessages },
                    cancellationToken).ConfigureAwait(false))
                .Select(m => m.Summary.Key)];

        if (keys.Count == 0)
        {
            return RuleRunSummary.Empty;
        }

        var summary = await ProcessAccountAsync(request.AccountId, keys, keys.ToHashSet(), request.ExecuteServerActions, allowBodyFetch: true, state: null, cancellationToken)
            .ConfigureAwait(false);
        LogOnDemandRun(_logger, request.AccountId, request.ExecuteServerActions, summary.MessagesEvaluated, summary.ActionsExecuted);
        return summary;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>> EnsureAnnotationsAsync(
        AccountId accountId,
        IReadOnlyList<MessageKey> keys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var own = keys.Where(k => k.AccountId == accountId).Distinct().Take(MaxMessagesPerRun).ToList();
        if (own.Count == 0)
        {
            return new Dictionary<MessageKey, RuleAnnotation>();
        }

        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!configuration.Rules.Any(r => r is not null && r.IsEnabled))
        {
            return new Dictionary<MessageKey, RuleAnnotation>();
        }

        var ruleSetHash = EvaluationHash(configuration);
        var existing = await _annotations.GetManyAsync(own, cancellationToken).ConfigureAwait(false);
        var stale = own.Where(k => !existing.TryGetValue(k, out var a) || a.RuleSetHash != ruleSetHash).ToList();
        if (stale.Count > 0)
        {
            // New messages that missed the cycle processing (cancelled cycle): a body rule may download their bodies.
            await ProcessAccountAsync(accountId, stale, stale.ToHashSet(), serverActions: false, allowBodyFetch: true, state: null, cancellationToken)
                .ConfigureAwait(false);
            existing = await _annotations.GetManyAsync(own, cancellationToken).ConfigureAwait(false);
        }

        return existing.Where(pair => pair.Value.RuleSetHash == ruleSetHash).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <inheritdoc />
    public void RequestRecompute()
    {
        lock (_gate)
        {
            _recomputePending = true;
            if (_recomputeRunning || _disposed || _lifetime.IsCancellationRequested)
            {
                return;
            }

            _recomputeRunning = true;
            _recomputeTask = Task.Run(RecomputeLoopAsync);
        }
    }

    /// <inheritdoc />
    public async Task<RuleRunSummary> RecomputeAnnotationsAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var ruleSetHash = EvaluationHash(configuration);
        lock (_gate)
        {
            _lastRuleSetHash = ruleSetHash;
        }

        if (!configuration.Rules.Any(r => r is not null && r.IsEnabled))
        {
            // Nothing can match: drop every annotation instead of writing an empty one per message.
            await _annotations.ClearAsync(cancellationToken).ConfigureAwait(false);
            _bodyCache.Clear();
            RaiseAnnotationsChanged(new RuleAnnotationsChangedEventArgs { IsBulkChange = true });
            LogRecomputed(_logger, 0, 0);
            return RuleRunSummary.Empty;
        }

        // Local only: never server actions and never body downloads (only bodies still held in memory are used).
        var state = new RunState(configuration, serverActions: false, allowBodyFetch: false);

        // Per configured account: messages of an account that is no longer configured (failed cleanup) can never be
        // annotated and must not hide the stale messages behind them.
        foreach (var account in configuration.Accounts.Where(a => a is not null))
        {
            var processed = new HashSet<MessageKey>();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stale = await _annotations.GetStaleKeysAsync(ruleSetHash, account.Id, BatchSize, cancellationToken).ConfigureAwait(false);

                // Keys that stay stale (vanished between query and write) are not retried.
                List<MessageKey> fresh = [.. stale.Where(k => k.AccountId == account.Id && processed.Add(k))];
                if (fresh.Count == 0)
                {
                    break;
                }

                await ProcessAccountAsync(account.Id, fresh, [], serverActions: false, allowBodyFetch: false, state, cancellationToken,
                    configuration: configuration, raiseEvents: false).ConfigureAwait(false);
                RaiseAnnotationsChanged(new RuleAnnotationsChangedEventArgs { IsBulkChange = true });
            }
        }

        var summary = state.ToSummary();
        LogRecomputed(_logger, summary.MessagesEvaluated, summary.AnnotationsChanged);
        return summary;
    }

    /// <inheritdoc />
    public async Task<RuleSimulationResult> SimulateAsync(IReadOnlyList<MailRule> rules, RuleSimulationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(request);
        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var accounts = configuration.Accounts.ToDictionary(a => a.Id);
        var messages = await _cache.QueryAsync(
            new MessageQuery
            {
                Accounts = request.AccountId is { } id ? [id] : [],
                Limit = Math.Clamp(request.MaxMessages, 1, RuleSimulationRequest.MaxMessagesLimit),
            },
            cancellationToken).ConfigureAwait(false);

        var now = _time.GetUtcNow();
        var matches = new List<RuleSimulationItem>();
        var warnings = new WarningCollector();
        var breaker = new TimeoutBreaker();
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!accounts.TryGetValue(message.Summary.Key.AccountId, out var account))
            {
                continue;
            }

            var applicable = breaker.Filter(RuleRequirements.ApplicableRules(rules, account));
            if (applicable.Count == 0)
            {
                continue;
            }

            var context = new RuleEvaluationContext(message.Summary, now)
            {
                PlainTextBody = _bodyCache.TryGet(message.Summary.Key),
                AccountDisplayName = account.DisplayName,
            };
            var result = _evaluator.Evaluate(applicable, context);
            warnings.AddRange(result.Warnings);
            breaker.Observe(applicable, result, warnings);
            if (result.Matches.Count > 0)
            {
                matches.Add(new RuleSimulationItem(message.Summary.Key, CleanText(message.Summary.Subject, RuleHistoryEntry.MaxSubjectLength) ?? string.Empty, result));
            }
        }

        return new RuleSimulationResult(messages.Count, matches, warnings.Items);
    }

    private async Task RecomputeLoopAsync()
    {
        var token = _lifetime.Token;
        while (true)
        {
            lock (_gate)
            {
                if (!_recomputePending || token.IsCancellationRequested)
                {
                    _recomputeRunning = false;
                    return;
                }

                _recomputePending = false;
            }

            try
            {
                await RecomputeAnnotationsAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lock (_gate)
                {
                    _recomputeRunning = false;
                }

                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecomputeFailed(_logger, ex);
            }
        }
    }

    /// <summary>
    /// Evaluates the rules for <paramref name="keys"/> of one account, persists changed annotations and (optionally)
    /// executes server actions. When the run allows body downloads (<paramref name="allowBodyFetch"/>, enabled account),
    /// <paramref name="fetchable"/> lists messages whose body may be downloaded; others only get a body from the
    /// in-memory cache, or when their annotation is missing or outdated.
    /// </summary>
    private async Task<RuleRunSummary> ProcessAccountAsync(
        AccountId accountId,
        IReadOnlyList<MessageKey> keys,
        HashSet<MessageKey> fetchable,
        bool serverActions,
        bool allowBodyFetch,
        RunState? state,
        CancellationToken cancellationToken,
        AppConfiguration? configuration = null,
        bool raiseEvents = true)
    {
        configuration ??= await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var account = configuration.Accounts.FirstOrDefault(a => a is not null && a.Id == accountId);
        if (account is null)
        {
            return RuleRunSummary.Empty;
        }

        var ruleSetHash = EvaluationHash(configuration);
        NoteRuleSet(ruleSetHash);
        if (!configuration.Rules.Any(r => r is not null && r.IsEnabled))
        {
            // No rule can match; stale annotations are removed by the recomputation the rule change scheduled.
            return RuleRunSummary.Empty;
        }

        state ??= new RunState(configuration, serverActions, allowBodyFetch);

        // A disabled account is never contacted by rules: local evaluation only.
        var accountServerActions = state.ServerActions && account.IsEnabled;
        var accountBodyFetch = state.AllowBodyFetch && account.IsEnabled;
        if (!account.IsEnabled && (state.ServerActions || state.AllowBodyFetch))
        {
            LogDisabledAccountLocalOnly(_logger, account.Id);
        }

        var allRules = RuleRequirements.ApplicableRules(configuration.Rules, account);
        var changedKeys = new List<MessageKey>();

        try
        {
            foreach (var batch in keys.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = await _annotations.GetManyAsync(batch, cancellationToken).ConfigureAwait(false);
                var toSave = new List<RuleAnnotation>();
                var notNew = new List<MessageKey>();
                foreach (var key in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (key.AccountId != accountId)
                    {
                        continue;
                    }

                    var cached = await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
                    if (cached is null)
                    {
                        continue;
                    }

                    existing.TryGetValue(key, out var previous);
                    var isCurrent = previous is not null && previous.RuleSetHash == ruleSetHash;
                    var rules = state.Breaker.Filter(allRules);
                    var rulesSuspended = rules.Count != allRules.Count;
                    var bodyRule = rules.FirstOrDefault(RuleRequirements.NeedsBody);
                    var mayFetch = accountBodyFetch && (fetchable.Contains(key) || !isCurrent);
                    var body = await GetBodyAsync(account, cached.Summary, bodyRule, mayFetch, state, cancellationToken)
                        .ConfigureAwait(false);
                    var bodyMissing = bodyRule is not null && body is null;
                    if (bodyMissing)
                    {
                        state.Warnings.Add(new RuleEvaluationWarning(
                            bodyRule!.Id, bodyRule.Name ?? string.Empty, RuleWarningKind.BodyUnavailable,
                            "Body conditions were not evaluated because the message body was not retrieved; they did not match."));
                    }

                    var context = new RuleEvaluationContext(cached.Summary, _time.GetUtcNow())
                    {
                        PlainTextBody = body,
                        AccountDisplayName = account.DisplayName,
                    };
                    var result = rules.Count == 0 ? RuleEvaluationResult.Empty : _evaluator.Evaluate(rules, context);
                    state.MessagesEvaluated++;
                    state.Warnings.AddRange(result.Warnings);
                    foreach (var suspended in state.Breaker.Observe(rules, result, state.Warnings))
                    {
                        LogRuleSuspended(_logger, account.Id, suspended.Id, MaxRegexTimeoutsPerRule);
                    }

                    // Without the body (or with a suspended rule) a current annotation, computed with complete input, is
                    // better than a guess.
                    var effective = isCurrent ? previous : null;
                    if (!((bodyMissing || rulesSuspended) && isCurrent))
                    {
                        var annotation = BuildAnnotation(key, result, ruleSetHash, _time.GetUtcNow(), state.Warnings);
                        effective = annotation;
                        if (!annotation.HasSameContent(previous))
                        {
                            toSave.Add(annotation);
                        }
                    }

                    // PopMan "NotNew": a message whose notification a rule suppresses is not new either.
                    if (effective is { SuppressNotification: true } && cached.Local.IsNew)
                    {
                        notNew.Add(key);
                    }

                    if (accountServerActions && result.Matches.Count > 0)
                    {
                        await ApplyServerActionsAsync(account, cached, result, state, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (toSave.Count > 0)
                {
                    await _annotations.SaveAsync(toSave, cancellationToken).ConfigureAwait(false);
                    state.AnnotationsChanged += toSave.Count;
                    changedKeys.AddRange(toSave.Select(a => a.Key));
                }

                if (notNew.Count > 0)
                {
                    await _cache.ClearNewAsync(notNew, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await FlushHistoryAsync(state).ConfigureAwait(false);
            var deferred = state.TakeDeferred();
            if (deferred.Count > 0)
            {
                // Destructive actions held back because a suspended rule could have protected the message.
                Defer(accountId, deferred);
            }

            // A rule's mark for deletion changes what the message list shows, like an annotation.
            var annotated = changedKeys.ToHashSet();
            changedKeys.AddRange(state.MarkedForDelete.Where(k => k.AccountId == accountId && annotated.Add(k)));
            if (raiseEvents && changedKeys.Count > 0)
            {
                RaiseAnnotationsChanged(new RuleAnnotationsChangedEventArgs { AccountId = accountId, Keys = changedKeys });
            }
        }

        return state.ToSummary();
    }

    private async Task<string?> GetBodyAsync(
        AccountSettings account,
        MessageSummary message,
        MailRule? bodyRule,
        bool mayFetch,
        RunState state,
        CancellationToken cancellationToken)
    {
        if (bodyRule is null)
        {
            return null;
        }

        if (_bodyCache.TryGet(message.Key) is { } cachedBody)
        {
            return cachedBody;
        }

        var settings = state.Settings;
        if (!mayFetch || !settings.AllowBodyFetchForRules || _bodyExtractor is null)
        {
            return null;
        }

        var maxBytes = settings.EffectiveMaxBodyFetchBytes;
        if (message.SizeBytes is { } size && size > maxBytes)
        {
            return null;
        }

        if (state.BodyBudget <= 0 || state.BodyFetchUnavailable.Contains(account.Id))
        {
            return null;
        }

        state.BodyBudget--;
        using var buffer = new MemoryStream();
        try
        {
            using var lease = _providers.AcquireProvider(account);
            if (!lease.Provider.Capabilities.HasFlag(ProviderCapabilities.RawMime))
            {
                state.BodyFetchUnavailable.Add(account.Id);
                return null;
            }

            // Read-only retrieval: IMAP BODY.PEEK (never sets \Seen), POP3 RETR (no server state); bounded by maxBytes.
            await lease.Provider.DownloadRawMessageAsync(message.Key, buffer, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The provider failed (network, authentication, timeout): no further downloads for this account in this run,
            // so one dead connection does not cost one connect timeout per message.
            state.BodyFetchUnavailable.Add(account.Id);
            if (ex is MailProviderException providerError)
            {
                LogBodyFetchFailed(_logger, account.Id, providerError.Category);
            }
            else
            {
                LogBodyFetchError(_logger, account.Id, ex);
            }

            return null;
        }

        try
        {
            if (buffer.Length > maxBytes)
            {
                return null;
            }

            buffer.Position = 0;
            var text = await _bodyExtractor.ExtractPlainTextAsync(buffer, settings.EffectiveMaxBodyTextChars, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return null;
            }

            if (text.Length > settings.EffectiveMaxBodyTextChars)
            {
                text = text[..settings.EffectiveMaxBodyTextChars];
            }

            state.BodiesFetched++;
            _bodyCache.Add(message.Key, text);
            return text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Extraction failure of this message only; the provider is fine.
            LogBodyFetchError(_logger, account.Id, ex);
            return null;
        }
    }

    private async Task ApplyServerActionsAsync(
        AccountSettings account,
        CachedMessage message,
        RuleEvaluationResult result,
        RunState state,
        CancellationToken cancellationToken)
    {
        var key = message.Summary.Key;
        var planned = new List<(MailRule Rule, RuleAction Action)>();
        foreach (var match in result.Matches)
        {
            var rule = match.Rule;
            var kept = match.Actions.ToList();
            foreach (var action in rule.Actions.Where(a => a is not null && Enum.IsDefined(a.Kind) && a.IsExecutedPerMessage))
            {
                var index = kept.IndexOf(action);
                string? reason = null;
                if (index >= 0)
                {
                    kept.RemoveAt(index);
                }
                else
                {
                    // The evaluator removed the action (not authorized, protected, conflicting, invalid).
                    reason = !rule.DestructiveActionsAuthorized && action.IsDestructive ? RuleHistoryReasons.NotAuthorized
                        : result.Warnings.Any(w => w.RuleId == rule.Id && w.Kind == RuleWarningKind.DestructiveActionProtected) ? RuleHistoryReasons.Protected
                        : result.Warnings.Any(w => w.RuleId == rule.Id && w.Kind == RuleWarningKind.ConflictingDestructiveAction) ? RuleHistoryReasons.ConflictingDestructiveAction
                        : null;
                    if (reason is null)
                    {
                        continue;
                    }
                }

                if (match.IsSimulation)
                {
                    // "Would do X" (with the reason it would still not happen, e.g. not authorized), once per rule definition.
                    if (await RecordOnceAsync(rule, key, action, RuleLedgerDisposition.Simulated, reason, state, cancellationToken).ConfigureAwait(false))
                    {
                        state.AddHistory(rule, message, action, RuleHistoryOutcome.Simulated, reason, _time.GetUtcNow());
                        state.ActionsSimulated++;
                    }
                }
                else if (reason is not null)
                {
                    await RecordSkipAsync(rule, message, action, reason, state, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    planned.Add((rule, action));
                }
            }
        }

        // Non-destructive actions first: after a move the message key is no longer valid in its old folder.
        var identity = ContentIdentity(message.Summary);
        foreach (var (rule, action) in planned.OrderBy(p => p.Action.IsDestructive ? 1 : 0))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // POP3 keeps no read state on the server: "Mark read" only sets the local read state, which never touches the
            // server, so it applies in read-only mode too.
            var localRead = action.Kind == RuleActionKind.MarkRead && account.Protocol == MailProtocol.Pop3;

            // "Mark for deletion" only sets a local mark: it applies in read-only mode too and never contacts the server.
            var localMark = action.Kind == RuleActionKind.MarkForDeletion;
            if (account.AccessMode != AccessMode.Manage && !localRead && !localMark)
            {
                await RecordSkipAsync(rule, message, action, RuleHistoryReasons.ReadOnlyAccount, state, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var attemptKey = LedgerKey(rule, key, action, RuleLedgerDisposition.Attempted, null, state);
            RuleLedgerKey? contentKey = identity is { } id ? LedgerKey(rule, id, action, RuleLedgerDisposition.Attempted, null, state) : null;
            if ((action.Kind == RuleActionKind.MarkRead && (localRead ? message.IsEffectivelyRead : message.Summary.IsRead == true))
                || (action.Kind == RuleActionKind.Flag && message.Summary.IsFlagged == true)
                // A mark this rule set itself is not reported again as "already applied" on the next cycle.
                || (localMark && message.Local.MarkedForDelete && !await _ledger.ContainsAsync(attemptKey, cancellationToken).ConfigureAwait(false)))
            {
                // Consumes the action: a later manual "unread"/"unflag" by the user is not overridden by this rule.
                await RecordSkipAsync(rule, message, action, RuleHistoryReasons.AlreadyApplied, state, cancellationToken).ConfigureAwait(false);
                await _ledger.TryRecordAsync(attemptKey, cancellationToken).ConfigureAwait(false);
                if (contentKey is { } consumed)
                {
                    await _ledger.TryRecordAsync(consumed, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            // The same message under a new provider key (moved back from the trash, UIDVALIDITY reset) is not processed again.
            if (contentKey is { } known && await _ledger.ContainsAsync(known, cancellationToken).ConfigureAwait(false))
            {
                if (await _ledger.TryRecordAsync(attemptKey, cancellationToken).ConfigureAwait(false))
                {
                    state.AddHistory(rule, message, action, RuleHistoryOutcome.Skipped, RuleHistoryReasons.AlreadyProcessed, _time.GetUtcNow());
                    state.ActionsSkipped++;
                }

                continue;
            }

            if (action.IsDestructive && state.Breaker.ProtectSuspended)
            {
                // A suspended rule with Protect might have protected this message: not executed now, retried after the
                // next successful cycle (no ledger entry).
                state.AddDeferred(key);
                continue;
            }

            if (action.IsDestructive && state.DestructiveCount >= state.DestructiveCap
                && !await _ledger.ContainsAsync(attemptKey, cancellationToken).ConfigureAwait(false))
            {
                // Not recorded in the ledger: an explicit later run may still execute it (again bounded by the maximum).
                if (!state.DestructiveLimitReached)
                {
                    state.DestructiveLimitReached = true;
                    state.Warnings.Add(new RuleEvaluationWarning(rule.Id, rule.Name ?? string.Empty, RuleWarningKind.DestructiveLimitReached,
                        string.Create(CultureInfo.InvariantCulture, $"The maximum of {state.DestructiveCap} destructive rule actions per run was reached; further destructive actions were skipped.")));
                    LogDestructiveLimitReached(_logger, account.Id, state.DestructiveCap);
                }

                state.AddHistory(rule, message, action, RuleHistoryOutcome.Skipped, RuleHistoryReasons.DestructiveLimitReached, _time.GetUtcNow());
                state.ActionsSkipped++;
                continue;
            }

            // Claim before sending: a crash between claim and execution misses the action instead of repeating it.
            if (!await _ledger.TryRecordAsync(attemptKey, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (contentKey is { } claimed)
            {
                await _ledger.TryRecordAsync(claimed, cancellationToken).ConfigureAwait(false);
            }

            if (action.IsDestructive)
            {
                state.DestructiveCount++;
            }

            if (localRead)
            {
                await MarkReadLocallyAsync(account, rule, message, action, state).ConfigureAwait(false);
            }
            else if (localMark)
            {
                await MarkForDeletionLocallyAsync(account, rule, message, action, state).ConfigureAwait(false);
            }
            else
            {
                await ExecuteAsync(account, rule, message, action, state).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Rule "Mark read" on an account without a server read state: sets the local read state only.</summary>
    private async Task MarkReadLocallyAsync(AccountSettings account, MailRule rule, CachedMessage message, RuleAction action, RunState state)
    {
        RuleHistoryOutcome outcome;
        string? reason;
        try
        {
            // Not cancellable once claimed, like a server action.
            await _cache.SetLocalReadAsync([message.Summary.Key], read: true, CancellationToken.None).ConfigureAwait(false);
            (outcome, reason) = (RuleHistoryOutcome.Executed, RuleHistoryReasons.LocalOnly);
            state.ActionsExecuted++;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogExecutionFailed(_logger, account.Id, rule.Id, action.Kind, ex);
            (outcome, reason) = (RuleHistoryOutcome.Failed, "Unexpected");
            state.ActionsFailed++;
        }

        state.AddHistory(rule, message, action, outcome, reason, _time.GetUtcNow());
        LogActionExecuted(_logger, account.Id, rule.Id, action.Kind, outcome, reason);
    }

    /// <summary>Rule "Mark for deletion": sets the local mark only; the user deletes marked messages later ("Delete marked").</summary>
    private async Task MarkForDeletionLocallyAsync(AccountSettings account, MailRule rule, CachedMessage message, RuleAction action, RunState state)
    {
        RuleHistoryOutcome outcome;
        string? reason;
        try
        {
            // Not cancellable once claimed, like the other executed actions.
            await _cache.SetMarkedForDeleteAsync([message.Summary.Key], marked: true, CancellationToken.None).ConfigureAwait(false);
            (outcome, reason) = (RuleHistoryOutcome.Executed, RuleHistoryReasons.LocalOnly);
            state.ActionsExecuted++;
            state.MarkedForDelete.Add(message.Summary.Key);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogExecutionFailed(_logger, account.Id, rule.Id, action.Kind, ex);
            (outcome, reason) = (RuleHistoryOutcome.Failed, "Unexpected");
            state.ActionsFailed++;
        }

        state.AddHistory(rule, message, action, outcome, reason, _time.GetUtcNow());
        LogActionExecuted(_logger, account.Id, rule.Id, action.Kind, outcome, reason);
    }

    private async Task ExecuteAsync(AccountSettings account, MailRule rule, CachedMessage message, RuleAction action, RunState state)
    {
        var request = new MessageOperationRequest
        {
            OperationId = Guid.NewGuid(),
            AccountId = account.Id,
            Kind = ToOperationKind(action.Kind),
            Messages = [message.Summary.Key],
            TargetFolderId = action.Kind == RuleActionKind.MoveToFolder ? action.Argument : null,
        };

        RuleHistoryOutcome outcome;
        string? reason;
        try
        {
            // Not cancellable once claimed: the operation service records an unknown outcome as Ambiguous itself.
            var result = await _operations.ExecuteAsync(request, CancellationToken.None).ConfigureAwait(false);
            var single = result.Outcomes.FirstOrDefault(o => o.Key == message.Summary.Key);
            if (action.Kind == RuleActionKind.MarkRead && single is { State: OperationState.Rejected }
                && string.Equals(single.ErrorCode, Operations.MessageOperationService.RejectionCodes.CapabilityMissing, StringComparison.Ordinal))
            {
                // POP3 keeps no read state on the server: the message is marked read in this application instead.
                await _cache.SetLocalReadAsync([message.Summary.Key], read: true, CancellationToken.None).ConfigureAwait(false);
                single = single with { State = OperationState.Confirmed, ErrorCode = RuleHistoryReasons.LocalOnly };
            }

            (outcome, reason) = single?.State switch
            {
                OperationState.Confirmed => (RuleHistoryOutcome.Executed, single.ErrorCode == RuleHistoryReasons.LocalOnly ? RuleHistoryReasons.LocalOnly : null),
                OperationState.Pending => (RuleHistoryOutcome.Executed, RuleHistoryReasons.PendingConfirmation),
                OperationState.Ambiguous => (RuleHistoryOutcome.Failed, RuleHistoryReasons.Ambiguous),
                null => (RuleHistoryOutcome.Failed, "NoOutcomeReported"),
                _ => (RuleHistoryOutcome.Failed, single.ErrorCode ?? single.State.ToString()),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogExecutionFailed(_logger, account.Id, rule.Id, action.Kind, ex);
            (outcome, reason) = (RuleHistoryOutcome.Failed, "Unexpected");
        }

        if (outcome == RuleHistoryOutcome.Executed)
        {
            state.ActionsExecuted++;
        }
        else
        {
            state.ActionsFailed++;
        }

        state.AddHistory(rule, message, action, outcome, reason, _time.GetUtcNow());
        LogActionExecuted(_logger, account.Id, rule.Id, action.Kind, outcome, reason);
    }

    private async Task RecordSkipAsync(MailRule rule, CachedMessage message, RuleAction action, string reason, RunState state, CancellationToken cancellationToken)
    {
        if (await RecordOnceAsync(rule, message.Summary.Key, action, RuleLedgerDisposition.Skipped, reason, state, cancellationToken).ConfigureAwait(false))
        {
            state.AddHistory(rule, message, action, RuleHistoryOutcome.Skipped, reason, _time.GetUtcNow());
            state.ActionsSkipped++;
        }
    }

    private Task<bool> RecordOnceAsync(
        MailRule rule,
        MessageKey key,
        RuleAction action,
        RuleLedgerDisposition disposition,
        string? detail,
        RunState state,
        CancellationToken cancellationToken) =>
        _ledger.TryRecordAsync(LedgerKey(rule, key, action, disposition, detail, state), cancellationToken);

    private static RuleLedgerKey LedgerKey(MailRule rule, MessageKey key, RuleAction action, RuleLedgerDisposition disposition, string? detail, RunState state) =>
        new(rule.Id, state.RuleHash(rule), key, action.Kind, disposition, detail);

    /// <summary>
    /// Provider-independent identity of a message for the executed-action ledger: a hash of its Message-ID, sender address
    /// and subject, which stay the same when the message is moved (new IMAP UID) or the server resets UIDVALIDITY. Null
    /// without a Message-ID. Two deliveries of an identical message (same Message-ID, sender and subject) count as one.
    /// </summary>
    internal static MessageKey? ContentIdentity(MessageSummary message)
    {
        var messageId = message.InternetMessageId?.Trim();
        if (string.IsNullOrEmpty(messageId))
        {
            return null;
        }

        var text = string.Join('\u001f', messageId, message.From?.Address?.Trim().ToUpperInvariant() ?? string.Empty, message.Subject ?? string.Empty);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return new MessageKey(message.Key.AccountId, ContentIdentityPrefix + hash);
    }

    /// <summary>Hash stored with annotations: the rule set plus the account settings the evaluation reads.</summary>
    private static string EvaluationHash(AppConfiguration configuration) =>
        RuleFingerprint.ComputeEvaluationInputs(configuration.Rules, configuration.Accounts);

    private void OnAccountsChanged(object? sender, EventArgs e) => RequestRecompute();

    /// <summary>Called under <see cref="_gate"/>.</summary>
    private void UnsubscribeAccounts()
    {
        if (_accountsSubscribed && _accountService is not null)
        {
            _accountService.AccountsChanged -= OnAccountsChanged;
            _accountsSubscribed = false;
        }
    }

    private async Task FlushHistoryAsync(RunState state)
    {
        var entries = state.TakeHistory();
        if (entries.Count == 0)
        {
            return;
        }

        try
        {
            // Not cancellable: the actions already happened and must stay traceable.
            await _history.AppendAsync(entries, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogHistoryWriteFailed(_logger, entries.Count, ex);
        }
    }

    /// <summary>Remembers the rule set; a change seen during normal processing schedules a recomputation.</summary>
    private void NoteRuleSet(string ruleSetHash)
    {
        bool changed;
        lock (_gate)
        {
            changed = _lastRuleSetHash is not null && _lastRuleSetHash != ruleSetHash;
            _lastRuleSetHash ??= ruleSetHash;
        }

        if (changed)
        {
            _bodyCache.Clear();
            RequestRecompute();
        }
    }

    private void Defer(AccountId accountId, IEnumerable<MessageKey> keys)
    {
        lock (_gate)
        {
            if (!_deferred.TryGetValue(accountId, out var set))
            {
                set = [];
                _deferred[accountId] = set;
            }

            foreach (var key in keys)
            {
                if (set.Count >= MaxDeferredPerAccount)
                {
                    LogDeferredLimit(_logger, accountId, MaxDeferredPerAccount);
                    break;
                }

                set.Add(key);
            }
        }
    }

    private List<MessageKey> TakeDeferred(AccountId accountId)
    {
        lock (_gate)
        {
            return _deferred.Remove(accountId, out var set) ? [.. set] : [];
        }
    }

    private void RaiseAnnotationsChanged(RuleAnnotationsChangedEventArgs args) =>
        SafeEventInvoker.Raise(AnnotationsChanged, this, args, _logger, nameof(AnnotationsChanged));

    private static List<MessageKey> Bound(List<MessageKey> keys) =>
        keys.Count <= MaxMessagesPerRun ? keys : keys.GetRange(0, MaxMessagesPerRun);

    internal static MessageOperationKind ToOperationKind(RuleActionKind kind) => kind switch
    {
        RuleActionKind.Flag => MessageOperationKind.Flag,
        RuleActionKind.MarkRead => MessageOperationKind.MarkRead,
        RuleActionKind.MoveToTrash => MessageOperationKind.MoveToTrash,
        RuleActionKind.MoveToFolder => MessageOperationKind.MoveToFolder,
        RuleActionKind.ReportSpam => MessageOperationKind.ReportSpam,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The action does not change server state."),
    };

    /// <summary>
    /// Builds the local annotation from every matching rule, in evaluation order. Highlight and categories of simulation
    /// rules are shown (a visible preview), but their SuppressNotification and PlaySound are not applied: a rule in
    /// simulation never changes what is announced.
    /// </summary>
    internal static RuleAnnotation BuildAnnotation(
        MessageKey key,
        RuleEvaluationResult result,
        string ruleSetHash,
        DateTimeOffset nowUtc,
        WarningCollector? warnings = null)
    {
        string? highlight = null;
        var categories = new List<string>();
        var ids = new List<Guid>();
        var names = new List<string>();
        var suppress = false;
        var sound = false;
        string? soundName = null;

        foreach (var match in result.Matches)
        {
            if (ids.Count < RuleAnnotation.MaxMatchedRules)
            {
                ids.Add(match.Rule.Id);
                names.Add(CleanText(match.Rule.Name, MaxRuleNameLength) ?? string.Empty);
            }

            foreach (var action in match.Actions)
            {
                switch (action.Kind)
                {
                    case RuleActionKind.Highlight:
                        if (TryNormalizeColor(action.Argument, out var color))
                        {
                            highlight ??= color;
                        }
                        else
                        {
                            warnings?.Add(new RuleEvaluationWarning(match.Rule.Id, match.Rule.Name ?? string.Empty, RuleWarningKind.InvalidAction,
                                "Highlight colour is not in the #RRGGBB format and was ignored."));
                        }

                        break;
                    case RuleActionKind.AssignCategory:
                        var category = CleanText(action.Argument, RuleAnnotation.MaxCategoryLength);
                        if (!string.IsNullOrEmpty(category) && categories.Count < RuleAnnotation.MaxCategories
                            && !categories.Contains(category, StringComparer.OrdinalIgnoreCase))
                        {
                            categories.Add(category);
                        }

                        break;
                    case RuleActionKind.SuppressNotification when !match.IsSimulation:
                        suppress = true;
                        break;
                    case RuleActionKind.PlaySound when !match.IsSimulation:
                        sound = true;
                        soundName ??= CleanSoundName(action.Argument);
                        break;
                }
            }
        }

        return new RuleAnnotation
        {
            Key = key,
            RuleSetHash = ruleSetHash,
            EvaluatedUtc = nowUtc,
            HighlightColor = highlight,
            Categories = categories,
            MatchedRuleIds = ids,
            MatchedRuleNames = names,
            SuppressNotification = suppress,
            SoundRequested = sound,
            SoundName = soundName,
        };
    }

    /// <summary>Accepts "#RRGGBB" or "RRGGBB" (hex digits only) and returns "#RRGGBB" in upper case.</summary>
    internal static bool TryNormalizeColor(string? value, out string color)
    {
        color = string.Empty;
        var text = value?.Trim() ?? string.Empty;
        if (text.StartsWith('#'))
        {
            text = text[1..];
        }

        if (text.Length != 6 || !text.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        color = "#" + text.ToUpperInvariant();
        return true;
    }

    /// <summary>A sound is referenced by a plain name (letters, digits, space, '.', '_', '-'); paths are never accepted.</summary>
    private static string? CleanSoundName(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxSoundNameLength
            || text.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '.' or '_' or '-')) || text.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return text;
    }

    /// <summary>Removes control characters, collapses to one line and truncates.</summary>
    internal static string? CleanText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value)
        {
            if (builder.Length >= maxLength)
            {
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var text = builder.ToString().Trim();
        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            text = text[..^1];
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>Bounded, de-duplicated warning list.</summary>
    internal sealed class WarningCollector
    {
        private readonly HashSet<(Guid, RuleWarningKind, string)> _seen = [];
        private readonly List<RuleEvaluationWarning> _items = [];

        public IReadOnlyList<RuleEvaluationWarning> Items => _items;

        public void Add(RuleEvaluationWarning warning)
        {
            if (_items.Count < RuleRunSummary.MaxWarnings && _seen.Add((warning.RuleId, warning.Kind, warning.Message)))
            {
                _items.Add(warning);
            }
        }

        public void AddRange(IEnumerable<RuleEvaluationWarning> warnings)
        {
            foreach (var warning in warnings)
            {
                Add(warning);
            }
        }
    }

    /// <summary>
    /// Per-run circuit breaker for regular-expression timeouts: a rule that timed out <see cref="MaxRegexTimeoutsPerRule"/>
    /// times is suspended for the rest of the run (it does not match, exactly like a condition that timed out). When a
    /// suspended active rule carries Protect, destructive actions are held back for the rest of the run.
    /// </summary>
    internal sealed class TimeoutBreaker
    {
        private readonly Dictionary<Guid, int> _timeouts = [];
        private readonly HashSet<Guid> _suspended = [];

        public bool ProtectSuspended { get; private set; }

        public IReadOnlyList<MailRule> Filter(IReadOnlyList<MailRule> rules) =>
            _suspended.Count == 0 ? rules : [.. rules.Where(r => r is not null && !_suspended.Contains(r.Id))];

        /// <summary>Counts the timeouts of <paramref name="result"/>; returns the rules suspended by them.</summary>
        public List<MailRule> Observe(IReadOnlyList<MailRule> rules, RuleEvaluationResult result, WarningCollector warnings)
        {
            List<MailRule> suspended = [];
            foreach (var warning in result.Warnings.Where(w => w.Kind == RuleWarningKind.RegexTimeout))
            {
                if (_suspended.Contains(warning.RuleId))
                {
                    continue;
                }

                var count = _timeouts[warning.RuleId] = _timeouts.GetValueOrDefault(warning.RuleId) + 1;
                if (count < MaxRegexTimeoutsPerRule || rules.FirstOrDefault(r => r is not null && r.Id == warning.RuleId) is not { } rule)
                {
                    continue;
                }

                _suspended.Add(rule.Id);
                suspended.Add(rule);
                if (rule.Mode == RuleExecutionMode.Active && rule.Actions.Any(a => a is not null && a.Kind == RuleActionKind.Protect))
                {
                    ProtectSuspended = true;
                }

                warnings.Add(new RuleEvaluationWarning(rule.Id, rule.Name ?? string.Empty, RuleWarningKind.RegexTimeout,
                    string.Create(CultureInfo.InvariantCulture, $"The rule timed out {count} times and was skipped for the rest of this run.")));
            }

            return suspended;
        }
    }

    /// <summary>Mutable state of one run (single-threaded).</summary>
    private sealed class RunState(AppConfiguration configuration, bool serverActions, bool allowBodyFetch)
    {
        private readonly Dictionary<Guid, (MailRule Rule, string Hash)> _ruleHashes = [];
        private List<RuleHistoryEntry> _history = [];
        private List<MessageKey> _deferred = [];

        public bool ServerActions { get; } = serverActions;

        /// <summary>Bodies may be downloaded in this run (not in a recompute or after a failed cycle).</summary>
        public bool AllowBodyFetch { get; } = allowBodyFetch;

        /// <summary>Accounts whose provider failed a body download in this run: no further downloads.</summary>
        public HashSet<AccountId> BodyFetchUnavailable { get; } = [];

        public TimeoutBreaker Breaker { get; } = new();

        public RuleExecutionSettings Settings { get; } = configuration.RuleExecution ?? new RuleExecutionSettings();

        public int DestructiveCap { get; } = Math.Clamp(configuration.General.MaxDestructiveRuleActionsPerRun, 0, MaxDestructiveActionsLimit);

        public int BodyBudget { get; set; } = (configuration.RuleExecution ?? new RuleExecutionSettings()).EffectiveMaxBodyFetchesPerCycle;

        public int DestructiveCount { get; set; }

        public bool DestructiveLimitReached { get; set; }

        public int MessagesEvaluated { get; set; }

        public int AnnotationsChanged { get; set; }

        public int BodiesFetched { get; set; }

        public int ActionsExecuted { get; set; }

        public int ActionsSimulated { get; set; }

        public int ActionsSkipped { get; set; }

        public int ActionsFailed { get; set; }

        /// <summary>Messages a rule marked for deletion in this run (the message list shows the mark after the run).</summary>
        public List<MessageKey> MarkedForDelete { get; } = [];

        public WarningCollector Warnings { get; } = new();

        public string RuleHash(MailRule rule)
        {
            if (_ruleHashes.TryGetValue(rule.Id, out var cached) && ReferenceEquals(cached.Rule, rule))
            {
                return cached.Hash;
            }

            var hash = RuleFingerprint.ComputeRule(rule);
            _ruleHashes[rule.Id] = (rule, hash);
            return hash;
        }

        public void AddHistory(MailRule rule, CachedMessage message, RuleAction action, RuleHistoryOutcome outcome, string? reason, DateTimeOffset nowUtc)
        {
            if (_history.Count >= MaxHistoryEntriesPerRun)
            {
                return;
            }

            _history.Add(new RuleHistoryEntry
            {
                TimeUtc = nowUtc,
                RuleId = rule.Id,
                RuleName = CleanText(rule.Name, RuleHistoryEntry.MaxRuleNameLength) ?? string.Empty,
                Message = message.Summary.Key,
                Action = action.Kind,
                ActionArgument = CleanText(action.Argument, RuleHistoryEntry.MaxReasonLength),
                Outcome = outcome,
                Reason = CleanText(reason, RuleHistoryEntry.MaxReasonLength),
                Subject = CleanText(message.Summary.Subject, RuleHistoryEntry.MaxSubjectLength),
            });
        }

        public void AddDeferred(MessageKey key)
        {
            if (!_deferred.Contains(key))
            {
                _deferred.Add(key);
            }
        }

        public List<MessageKey> TakeDeferred()
        {
            var taken = _deferred;
            _deferred = [];
            return taken;
        }

        public List<RuleHistoryEntry> TakeHistory()
        {
            var taken = _history;
            _history = [];
            return taken;
        }

        public RuleRunSummary ToSummary() => new()
        {
            MessagesEvaluated = MessagesEvaluated,
            AnnotationsChanged = AnnotationsChanged,
            BodiesFetched = BodiesFetched,
            ActionsExecuted = ActionsExecuted,
            ActionsSimulated = ActionsSimulated,
            ActionsSkipped = ActionsSkipped,
            ActionsFailed = ActionsFailed,
            DestructiveLimitReached = DestructiveLimitReached,
            Warnings = [.. Warnings.Items],
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Rules after the sync cycle of account {AccountId}: {Evaluated} message(s) evaluated, {Executed} action(s) executed, {Simulated} simulated, {Skipped} skipped, {Failed} failed, {Warnings} warning(s).")]
    private static partial void LogCycleProcessed(ILogger logger, AccountId accountId, int evaluated, int executed, int simulated, int skipped, int failed, int warnings);

    [LoggerMessage(Level = LogLevel.Information, Message = "On-demand rule run for account {AccountId} (server actions: {ServerActions}): {Evaluated} message(s) evaluated, {Executed} action(s) executed.")]
    private static partial void LogOnDemandRun(ILogger logger, AccountId accountId, bool serverActions, int evaluated, int executed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rule annotations recomputed: {Evaluated} message(s) evaluated, {Changed} annotation(s) changed.")]
    private static partial void LogRecomputed(ILogger logger, int evaluated, int changed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recomputing rule annotations failed.")]
    private static partial void LogRecomputeFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message body for rules of account {AccountId} could not be retrieved ({Category}); body conditions do not match.")]
    private static partial void LogBodyFetchFailed(ILogger logger, AccountId accountId, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message body for rules of account {AccountId} could not be read; body conditions do not match.")]
    private static partial void LogBodyFetchError(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: the maximum of {Cap} destructive rule action(s) per run was reached; further destructive actions were skipped.")]
    private static partial void LogDestructiveLimitReached(ILogger logger, AccountId accountId, int cap);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rule {RuleId} on account {AccountId}: {Action} {Outcome} ({Reason}).")]
    private static partial void LogActionExecuted(ILogger logger, AccountId accountId, Guid ruleId, RuleActionKind action, RuleHistoryOutcome outcome, string? reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Rule {RuleId} on account {AccountId}: executing {Action} failed unexpectedly.")]
    private static partial void LogExecutionFailed(ILogger logger, AccountId accountId, Guid ruleId, RuleActionKind action, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Writing {Count} rule history entr(ies) failed.")]
    private static partial void LogHistoryWriteFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} is disabled: rules are evaluated locally only (no body downloads, no server actions).")]
    private static partial void LogDisabledAccountLocalOnly(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: rule {RuleId} timed out {Count} times and is skipped for the rest of this run.")]
    private static partial void LogRuleSuspended(ILogger logger, AccountId accountId, Guid ruleId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: more than {Limit} messages are waiting for rule server actions after failed cycles; the rest are not deferred.")]
    private static partial void LogDeferredLimit(ILogger logger, AccountId accountId, int limit);
}
