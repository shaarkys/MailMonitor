using System.Globalization;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Internal;
using MailMonitor.Application.Providers;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Sync;

/// <summary>
/// Background monitoring. Every enabled account has an independent worker loop; a per-account gate
/// prevents overlapping cycles and a global limiter bounds the number of simultaneous cycles.
/// Register the same singleton instance as <see cref="IHostedService"/> and <see cref="ISyncCoordinator"/>.
/// </summary>
public sealed partial class SyncCoordinator : BackgroundService, ISyncCoordinator, ISyncCycleProcessorRegistry
{
    /// <summary>Scope identifier used in the cache when the provider's inbox is monitored.</summary>
    public const string InboxScopeId = "inbox";

    internal const int InitialMessageLimit = 500;

    /// <summary>Upper bound of pages followed per scope and cycle; the cursor persists, so the next cycle continues.</summary>
    internal const int MaxPagesPerScope = 100;

    internal static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan BackoffCap = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan NonRetryableFailureDelay = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MinimumRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound for a server-requested Retry-After; larger values are clamped.</summary>
    internal static readonly TimeSpan MaxServerRetryDelay = TimeSpan.FromHours(6);

    private const int MaxLastErrorLength = 300;
    private static readonly TimeSpan MaxSingleWait = TimeSpan.FromHours(12);
    private static readonly TimeSpan LoopFaultDelay = TimeSpan.FromSeconds(30);

    /// <summary>Minimum time between the start of a cycle and a cycle triggered by a push notification.</summary>
    internal static readonly TimeSpan PushCoalesceInterval = TimeSpan.FromSeconds(5);

    private readonly IAccountService _accountService;
    private readonly IConfigurationStore _configurationStore;
    private readonly IMailboxCache _cache;
    private readonly IMailProviderRegistry _providers;
    private readonly TimeProvider _time;
    private readonly ILogger<SyncCoordinator> _logger;
    private readonly Func<double> _jitter;
    private readonly AccountSyncGate _syncGate;

    private readonly Lock _workersGate = new();
    private readonly Dictionary<AccountId, AccountSyncWorker> _workers = [];
    private readonly HashSet<AccountId> _knownDisabled = [];
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _processorsGate = new();
    private ISyncCycleProcessor[] _cycleProcessors = [];

    private SemaphoreSlim _concurrencyLimiter;
    private int _maxConcurrency;
    private volatile bool _paused;
    private volatile bool _running;
    private volatile bool _loaded;

    public SyncCoordinator(
        IAccountService accountService,
        IConfigurationStore configurationStore,
        IMailboxCache cache,
        IMailProviderRegistry providers,
        TimeProvider timeProvider,
        ILogger<SyncCoordinator> logger,
        AccountSyncGate? syncGate = null)
        : this(accountService, configurationStore, cache, providers, timeProvider, logger, jitter: null, syncGate)
    {
    }

    /// <param name="jitter">Source of uniformly distributed values in [0, 1) for backoff jitter (tests).</param>
    internal SyncCoordinator(
        IAccountService accountService,
        IConfigurationStore configurationStore,
        IMailboxCache cache,
        IMailProviderRegistry providers,
        TimeProvider timeProvider,
        ILogger<SyncCoordinator> logger,
        Func<double>? jitter,
        AccountSyncGate? syncGate = null)
    {
        ArgumentNullException.ThrowIfNull(accountService);
        ArgumentNullException.ThrowIfNull(configurationStore);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _accountService = accountService;
        _configurationStore = configurationStore;
        _cache = cache;
        _providers = providers;
        _time = timeProvider;
        _logger = logger;
        _jitter = jitter ?? CreateDefaultJitter();
        _syncGate = syncGate ?? new AccountSyncGate();
        _maxConcurrency = new GeneralSettings().MaxConcurrentSyncs;
        _concurrencyLimiter = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
        _accountService.AccountsChanged += OnAccountsChanged;
    }

    public event EventHandler<SyncCompletedEventArgs>? SyncCompleted;

    public event EventHandler<AccountStatusChangedEventArgs>? StatusChanged;

    public bool IsPaused => _paused;

    /// <inheritdoc />
    public IDisposable AddCycleProcessor(ISyncCycleProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        lock (_processorsGate)
        {
            _cycleProcessors = [.. _cycleProcessors, processor];
        }

        return new CycleProcessorRegistration(this, processor);
    }

    public void Pause()
    {
        if (_paused)
        {
            return;
        }

        _paused = true;
        LogPaused(_logger);
        WakeAllWorkers();
    }

    public void Resume()
    {
        if (!_paused)
        {
            return;
        }

        _paused = false;
        LogResumed(_logger);
        WakeAllWorkers();
    }

    public async Task RefreshAsync(AccountId? accountId, CancellationToken cancellationToken)
    {
        if (!_loaded)
        {
            await ReloadAccountsAsync(cancellationToken).ConfigureAwait(false);
        }

        List<AccountSyncWorker> targets;
        lock (_workersGate)
        {
            if (accountId is { } id)
            {
                targets = _workers.TryGetValue(id, out var worker) ? [worker] : [];
            }
            else
            {
                targets = [.. _workers.Values];
            }
        }

        if (targets.Count == 0)
        {
            LogRefreshIgnored(_logger, accountId);
            return;
        }

        await Task.WhenAll(targets.Select(w => RefreshWorkerAsync(w, cancellationToken))).ConfigureAwait(false);
    }

    public async Task ReloadAccountsAsync(CancellationToken cancellationToken)
    {
        await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Read before the accounts: settings may be newer than their version (reloaded once more), never older.
            var versions = _syncGate.SnapshotVersions();
            var accounts = await _accountService.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            UpdateConcurrencyLimit(configuration.General.MaxConcurrentSyncs);

            var enabled = accounts.Where(a => a.IsEnabled).ToDictionary(a => a.Id);
            var disabled = accounts.Where(a => !a.IsEnabled).Select(a => a.Id).ToHashSet();

            List<AccountSyncWorker> removed;
            List<(AccountSyncWorker Worker, AccountSettings Settings)> changed = [];
            List<AccountSettings> added;
            lock (_workersGate)
            {
                removed = [.. _workers.Values.Where(w => !enabled.ContainsKey(w.AccountId))];
                foreach (var worker in removed)
                {
                    _workers.Remove(worker.AccountId);
                }

                foreach (var worker in _workers.Values)
                {
                    changed.Add((worker, enabled[worker.AccountId]));
                }

                added = [.. enabled.Values.Where(a => !_workers.ContainsKey(a.Id))];
            }

            var existing = accounts.Select(a => a.Id).ToHashSet();
            foreach (var worker in removed)
            {
                await StopWorkerAsync(worker).ConfigureAwait(false);
                if (!existing.Contains(worker.AccountId))
                {
                    await DeleteRemovedAccountDataAsync(worker.AccountId).ConfigureAwait(false);
                }
            }

            foreach (var (worker, settings) in changed)
            {
                await ApplySettingsChangeAsync(worker, settings, versions.GetValueOrDefault(settings.Id), cancellationToken).ConfigureAwait(false);
            }

            foreach (var settings in added)
            {
                var worker = await CreateWorkerAsync(settings, versions.GetValueOrDefault(settings.Id), cancellationToken).ConfigureAwait(false);
                lock (_workersGate)
                {
                    _workers[settings.Id] = worker;
                    _knownDisabled.Remove(settings.Id);
                }

                RaiseStatusChanged(worker.Status);
                StartLoopIfRunning(worker);
            }

            await PublishDisabledStatusesAsync(disabled, cancellationToken).ConfigureAwait(false);
            _loaded = true;
            LogReloaded(_logger, enabled.Count, added.Count, removed.Count);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public override void Dispose()
    {
        _accountService.AccountsChanged -= OnAccountsChanged;
        if (!_lifetime.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }

        base.Dispose();
        lock (_workersGate)
        {
            foreach (var worker in _workers.Values)
            {
                worker.Dispose();
            }

            _workers.Clear();
        }

        _lifetime.Dispose();
        _reloadGate.Dispose();
        _concurrencyLimiter.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var registration = stoppingToken.Register(() => _lifetime.Cancel()).ConfigureAwait(false);
        _running = true;
        try
        {
            await ReloadAccountsAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep the host alive; the next AccountsChanged notification retries the reload.
            LogReloadFailed(_logger, ex);
        }

        List<AccountSyncWorker> workers;
        lock (_workersGate)
        {
            workers = [.. _workers.Values];
        }

        foreach (var worker in workers)
        {
            StartLoopIfRunning(worker);
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            _running = false;
            lock (_workersGate)
            {
                workers = [.. _workers.Values];
            }

            foreach (var worker in workers)
            {
                await StopWorkerAsync(worker).ConfigureAwait(false);
            }
        }
    }

    private static Func<double> CreateDefaultJitter()
    {
        var random = new Random();
        var gate = new Lock();

        // Jitter only spreads retries over time; it has no security purpose.
#pragma warning disable CA5394 // Do not use insecure randomness
        return () =>
        {
            lock (gate)
            {
                return random.NextDouble();
            }
        };
#pragma warning restore CA5394
    }

    private static TimeSpan EffectivePollInterval(AccountSettings settings) =>
        settings.PollInterval < AccountSettings.MinimumPollInterval ? AccountSettings.MinimumPollInterval : settings.PollInterval;

    private void OnAccountsChanged(object? sender, EventArgs e) => _ = ReloadInBackgroundAsync();

    private async Task ReloadInBackgroundAsync()
    {
        try
        {
            await ReloadAccountsAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (ObjectDisposedException)
        {
            // The coordinator was disposed while the notification was in flight.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogReloadFailed(_logger, ex);
        }
    }

    private void UpdateConcurrencyLimit(int configured)
    {
        var limit = Math.Clamp(configured, 1, 64);
        if (limit == _maxConcurrency)
        {
            return;
        }

        // SemaphoreSlim cannot be resized. Cycles keep the instance they acquired and release it;
        // new cycles use the new limiter. The old one is left to the GC (it never allocates a wait handle).
        _maxConcurrency = limit;
        Volatile.Write(ref _concurrencyLimiter, new SemaphoreSlim(limit, limit));
    }

    private async Task<AccountSyncWorker> CreateWorkerAsync(AccountSettings settings, AccountSyncVersion version, CancellationToken cancellationToken)
    {
        AccountRuntimeStatus? persisted = null;
        try
        {
            persisted = await _cache.GetStatusAsync(settings.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogStatusLoadFailed(_logger, settings.Id, ex);
        }

        var now = _time.GetUtcNow();
        var interval = EffectivePollInterval(settings);
        var next = persisted?.LastAttemptUtc is { } lastAttempt ? AddClamped(lastAttempt, interval) : now;
        var longestWait = interval;
        if (persisted is { ConsecutiveFailures: > 0, NextScheduledUtc: { } retryAt })
        {
            // Keep the backoff, Retry-After or non-retryable delay of the last failure across restarts
            // and disable/enable, so the server is not hammered after every start.
            if (retryAt > next)
            {
                next = retryAt;
            }

            longestWait = Max(interval, Max(NonRetryableFailureDelay, Max(BackoffCap, MaxServerRetryDelay)));
        }

        if (next < now)
        {
            next = now;
        }
        else if (next > AddClamped(now, longestWait))
        {
            // The clock moved backwards; never wait longer than the longest delay this class schedules.
            next = AddClamped(now, longestWait);
        }

        var status = new AccountRuntimeStatus
        {
            AccountId = settings.Id,
            // ConsecutiveFailures also covers a failed account that was disabled and is now enabled again.
            State = persisted is { State: AccountConnectionState.Error } or { ConsecutiveFailures: > 0 }
                ? AccountConnectionState.Error
                : AccountConnectionState.Idle,
            Authentication = persisted?.Authentication ?? AuthenticationStatus.Unknown,
            LastAttemptUtc = persisted?.LastAttemptUtc,
            LastSuccessUtc = persisted?.LastSuccessUtc,
            NextScheduledUtc = next,
            LastError = persisted?.LastError,
            ConsecutiveFailures = persisted?.ConsecutiveFailures ?? 0,
        };

        var worker = new AccountSyncWorker(settings, status, version, _lifetime.Token);
        await PersistStatusAsync(worker, status).ConfigureAwait(false);
        return worker;
    }

    private async Task ApplySettingsChangeAsync(
        AccountSyncWorker worker, AccountSettings settings, AccountSyncVersion version, CancellationToken cancellationToken)
    {
        var previous = worker.Settings;
        if (!worker.TryUpdateSettings(settings, version))
        {
            // The account changed again after this reload read it; the reload for that change follows.
            return;
        }

        if (!AccountConnectionSettings.AreEquivalent(previous, settings))
        {
            // Wait for a running cycle so the provider is never disposed underneath it.
            await worker.CycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _providers.ReleaseAsync(settings.Id).ConfigureAwait(false);
                LogProviderReleasedAfterChange(_logger, settings.Id);
            }
            finally
            {
                worker.CycleGate.Release();
            }
        }

        if (version != worker.Version)
        {
            // New server or login name: synchronize now instead of at the old connection's (possibly backed-off) time.
            await worker.CycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (worker.AdoptConnection(settings, version, _paused, _time.GetUtcNow()))
                {
                    await PublishStatusAsync(worker, worker.Status).ConfigureAwait(false);
                }
            }
            finally
            {
                worker.CycleGate.Release();
            }
        }
        else if (previous.PollInterval != settings.PollInterval)
        {
            var status = worker.Status;
            var now = _time.GetUtcNow();
            var next = status.LastAttemptUtc is { } lastAttempt && status.ConsecutiveFailures == 0
                ? AddClamped(lastAttempt, EffectivePollInterval(settings))
                : status.NextScheduledUtc ?? now;
            if (next < now)
            {
                next = now;
            }

            worker.Status = status with { NextScheduledUtc = next };
        }

        worker.Wake();
    }

    private async Task StopWorkerAsync(AccountSyncWorker worker)
    {
        if (!worker.Cancellation.IsCancellationRequested)
        {
            await worker.Cancellation.CancelAsync().ConfigureAwait(false);
        }

        if (worker.Loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping.
            }
        }

        // A manual refresh may still be unwinding; wait for it before closing the connection.
        await worker.CycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _providers.ReleaseAsync(worker.AccountId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProviderReleaseFailed(_logger, worker.AccountId, ex);
        }
        finally
        {
            worker.CycleGate.Release();
        }

        LogWorkerStopped(_logger, worker.AccountId);
    }

    /// <summary>
    /// The account service deletes a removed account's cached data immediately, but a cycle that was
    /// already running may have committed messages, cursors or status rows afterwards. Once the
    /// worker has stopped (no cycle can run any more) the data is deleted again, so nothing is orphaned.
    /// </summary>
    private async Task DeleteRemovedAccountDataAsync(AccountId accountId)
    {
        try
        {
            await _cache.DeleteAccountDataAsync(accountId, CancellationToken.None).ConfigureAwait(false);
            LogRemovedAccountDataDeleted(_logger, accountId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRemovedAccountDataDeleteFailed(_logger, accountId, ex);
        }
    }

    private async Task PublishDisabledStatusesAsync(HashSet<AccountId> disabled, CancellationToken cancellationToken)
    {
        List<AccountId> newlyDisabled;
        lock (_workersGate)
        {
            _knownDisabled.IntersectWith(disabled);
            newlyDisabled = [.. disabled.Where(_knownDisabled.Add)];
        }

        foreach (var accountId in newlyDisabled)
        {
            AccountRuntimeStatus? persisted = null;
            try
            {
                persisted = await _cache.GetStatusAsync(accountId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogStatusLoadFailed(_logger, accountId, ex);
            }

            // A disabled account has no schedule, but the retry-not-before time of a failed account (backoff,
            // Retry-After or the long non-retryable delay) is kept so CreateWorkerAsync honours it on re-enable.
            var status = (persisted ?? new AccountRuntimeStatus { AccountId = accountId }) with
            {
                State = AccountConnectionState.Disabled,
                NextScheduledUtc = persisted is { ConsecutiveFailures: > 0 } ? persisted.NextScheduledUtc : null,
            };
            await PersistStatusCoreAsync(status).ConfigureAwait(false);
            RaiseStatusChanged(status);
        }
    }

    private void StartLoopIfRunning(AccountSyncWorker worker)
    {
        lock (_workersGate)
        {
            if (_running && worker.Loop is null && !worker.Cancellation.IsCancellationRequested)
            {
                worker.Loop = Task.Run(() => RunWorkerLoopAsync(worker));
            }
        }
    }

    private void WakeAllWorkers()
    {
        lock (_workersGate)
        {
            foreach (var worker in _workers.Values)
            {
                worker.Wake();
            }
        }
    }

    private async Task RunWorkerLoopAsync(AccountSyncWorker worker)
    {
        var cancellationToken = worker.Cancellation.Token;
        LogWorkerStarted(_logger, worker.AccountId);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_paused)
                {
                    if (!worker.PausedPublished)
                    {
                        worker.PausedPublished = true;
                        await PublishStatusAsync(worker, worker.Status with { State = AccountConnectionState.Paused }).ConfigureAwait(false);
                    }

                    await worker.WaitAsync(Timeout.InfiniteTimeSpan, _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (worker.PausedPublished)
                {
                    worker.PausedPublished = false;
                    var status = worker.Status;
                    var restored = status.ConsecutiveFailures > 0 ? AccountConnectionState.Error : AccountConnectionState.Idle;
                    await PublishStatusAsync(worker, status with { State = restored }).ConfigureAwait(false);
                }

                var due = (worker.Status.NextScheduledUtc ?? _time.GetUtcNow()) - _time.GetUtcNow();
                if (due > TimeSpan.Zero)
                {
                    var wait = due < MaxSingleWait ? due : MaxSingleWait;

                    // Push (IMAP IDLE) replaces the plain timer only while the account is healthy; after a failure the
                    // backoff schedule applies unchanged.
                    if (worker.Status.ConsecutiveFailures != 0)
                    {
                        await worker.WaitAsync(wait, _time, cancellationToken).ConfigureAwait(false);
                    }
                    else if (await WaitForPushAsync(worker, wait, cancellationToken).ConfigureAwait(false)
                        && await WaitForPushCoalescingAsync(worker, cancellationToken).ConfigureAwait(false)
                        && !_paused)
                    {
                        await RunCycleAsync(worker, isManual: false, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                await RunCycleAsync(worker, isManual: false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Cycle failures are handled inside RunCycleAsync; this protects the loop itself.
                LogWorkerLoopFault(_logger, worker.AccountId, ex);
                try
                {
                    await Task.Delay(LoopFaultDelay, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Waits up to <paramref name="maxWait"/> for the next scheduled cycle. When the account's provider can push change
    /// notifications (<see cref="IPushNotifyingMailProvider"/> and <see cref="ProviderCapabilities.PushNotifications"/>),
    /// the wait also ends as soon as the server reports a change. The worker's wake signal (pause, settings change,
    /// manual refresh) ends the wait in either case. Push failures are logged and the remaining time is waited with the
    /// timer, so the poll interval stays the safety net and a broken push connection is retried at most once per cycle.
    /// </summary>
    /// <returns>True when the server reported changes; false when the timer elapsed or the worker was woken.</returns>
    private async Task<bool> WaitForPushAsync(AccountSyncWorker worker, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        var settings = worker.Settings;
        MailProviderLease? lease = null;
        try
        {
            lease = _providers.AcquireProvider(settings);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // The next cycle reports provider problems; here the timer is enough.
            LogPushUnavailable(_logger, settings.Id, ex);
        }

        using (lease)
        {
            if (lease?.Provider is not IPushNotifyingMailProvider push
                || !lease.Provider.Capabilities.HasFlag(ProviderCapabilities.PushNotifications))
            {
                lease?.Dispose();
                await worker.WaitAsync(maxWait, _time, cancellationToken).ConfigureAwait(false);
                return false;
            }

            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timerTask = worker.WaitAsync(maxWait, _time, waitCancellation.Token);
            var folderId = !MonitoredFolderSelection.UsesAllFolders(settings) && settings.MonitoredFolders.Count > 0
                ? settings.MonitoredFolders.FirstOrDefault(f => !worker.MissingFolders.Contains(f)) ?? settings.MonitoredFolders[0]
                : null;
            var pushTask = push.WaitForChangesAsync(folderId, maxWait, waitCancellation.Token);
            LogPushWaiting(_logger, settings.Id, maxWait);

            var first = await Task.WhenAny(timerTask, pushTask).ConfigureAwait(false);
            if (first == pushTask)
            {
                bool changed;
                try
                {
                    changed = await pushTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The provider was disposed (account changed); the timer or wake signal decides.
                    changed = false;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    LogPushFailed(_logger, settings.Id, ex);
                    changed = false;
                }

                if (changed)
                {
                    await waitCancellation.CancelAsync().ConfigureAwait(false);
                    await ObserveCancelledWaitAsync(timerTask, cancellationToken).ConfigureAwait(false);
                    LogPushReceived(_logger, settings.Id);
                    return true;
                }

                // Push not usable right now or its own deadline passed: wait for the schedule as usual.
                await timerTask.ConfigureAwait(false);
                return false;
            }

            // The schedule is due or the worker was woken: end the push wait before the lease is released.
            await waitCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await pushTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected: the wait was cancelled above.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPushFailed(_logger, settings.Id, ex);
            }

            await timerTask.ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// After a push notification, waits until at least <see cref="PushCoalesceInterval"/> has passed since the last
    /// attempt, so a server that reports changes continuously cannot cause back-to-back cycles.
    /// </summary>
    /// <returns>False when the worker was woken meanwhile (the loop then re-evaluates pause and schedule).</returns>
    private async Task<bool> WaitForPushCoalescingAsync(AccountSyncWorker worker, CancellationToken cancellationToken)
    {
        if (worker.Status.LastAttemptUtc is not { } lastAttempt)
        {
            return true;
        }

        var remaining = lastAttempt + PushCoalesceInterval - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return true;
        }

        var target = _time.GetUtcNow() + remaining;
        await worker.WaitAsync(remaining, _time, cancellationToken).ConfigureAwait(false);
        return _time.GetUtcNow() >= target;
    }

    private static async Task ObserveCancelledWaitAsync(Task wait, CancellationToken cancellationToken)
    {
        try
        {
            await wait.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The timer wait was cancelled because push reported changes.
        }
    }

    private async Task RefreshWorkerAsync(AccountSyncWorker worker, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, worker.Cancellation.Token);
        try
        {
            await RunCycleAsync(worker, isManual: true, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && worker.Cancellation.IsCancellationRequested)
        {
            // The account was removed/disabled or the application is shutting down.
            LogRefreshIgnored(_logger, worker.AccountId);
            return;
        }

        // The schedule changed; let the loop re-evaluate it.
        worker.Wake();
    }

    /// <summary>
    /// Runs one cycle. When the account's connection is changed meanwhile the cycle is cancelled (it must not write into the
    /// cache of the new mailbox) and started again with the new settings.
    /// </summary>
    private async Task RunCycleAsync(AccountSyncWorker worker, bool isManual, CancellationToken cancellationToken)
    {
        while (await RunCycleOnceAsync(worker, isManual, cancellationToken).ConfigureAwait(false))
        {
            LogCycleSuperseded(_logger, worker.AccountId);
        }
    }

    /// <returns>True when the cycle was superseded by a connection change and must be run again.</returns>
    private async Task<bool> RunCycleOnceAsync(AccountSyncWorker worker, bool isManual, CancellationToken cancellationToken)
    {
        CycleOutcome? outcome = null;
        var superseded = false;
        var progress = new CycleProgress();
        try
        {
            await worker.CycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!isManual && _paused)
                {
                    return false;
                }

                var limiter = Volatile.Read(ref _concurrencyLimiter);
                await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!isManual && _paused)
                    {
                        return false;
                    }

                    using var entry = await _syncGate.EnterCycleAsync(worker.AccountId, cancellationToken).ConfigureAwait(false);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Superseded);
                    try
                    {
                        if (!await EnsureCurrentSettingsAsync(worker, entry.Version, linked.Token).ConfigureAwait(false))
                        {
                            return false;
                        }

                        progress.IsListingAfterReset = entry.IsListingAfterReset;
                        outcome = await ExecuteCycleAsync(worker, progress, linked.Token).ConfigureAwait(false);
                        if (outcome.Completed is { Success: true } && !progress.HasUnfinishedInitialListing)
                        {
                            entry.CompleteListingAfterReset();
                        }
                    }
                    catch (OperationCanceledException) when (entry.Superseded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        superseded = true;
                    }

                    if (entry.Superseded.IsCancellationRequested && entry.IsMailboxResetRequested)
                    {
                        // Whatever the cycle found belongs to the old mailbox, whose cached data is deleted next.
                        cancellationToken.ThrowIfCancellationRequested();
                        return true;
                    }
                }
                finally
                {
                    limiter.Release();
                }
            }
            finally
            {
                worker.CycleGate.Release();
            }
        }
        catch (OperationCanceledException) when (progress.NewlyDiscovered.Count > 0)
        {
            await ReportCancelledCycleAsync(worker, progress, cancellationToken).ConfigureAwait(false);
            throw;
        }

        if (superseded)
        {
            // Same mailbox (port or security changed): the committed pages stay in the cache.
            if (progress.NewlyDiscovered.Count > 0)
            {
                await ReportCancelledCycleAsync(worker, progress, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }

        if (outcome is null)
        {
            return false;
        }

        // Events are raised after the gates are released so handlers may safely trigger new work.
        RaiseStatusChanged(outcome.Status);
        if (outcome.Completed is { } completed)
        {
            // Processors (rules) run before SyncCompleted, so notification handlers see their results.
            await RunCycleProcessorsAsync(progress.ToReport(worker.AccountId, completed.Success), cancellationToken).ConfigureAwait(false);
            SafeEventInvoker.Raise(SyncCompleted, this, completed, _logger, nameof(SyncCompleted));
        }

        return false;
    }

    /// <summary>
    /// Pages committed before the cancellation are cached; on the next cycle they are no longer "new", so they must be
    /// reported now or their notification (and their rule server actions, which the processors defer for a failed report)
    /// is lost for good.
    /// </summary>
    private async Task ReportCancelledCycleAsync(AccountSyncWorker worker, CycleProgress progress, CancellationToken cancellationToken)
    {
        await RunCycleProcessorsAsync(progress.ToReport(worker.AccountId, success: false), cancellationToken).ConfigureAwait(false);
        SafeEventInvoker.Raise(SyncCompleted, this, progress.ToEventArgs(worker.AccountId, success: false, error: null), _logger, nameof(SyncCompleted));
    }

    /// <summary>
    /// The account service changes a connection before the coordinator has reloaded the accounts. A worker with settings of
    /// an older version reads the current ones here, so it never synchronizes the old mailbox into the reset cache.
    /// </summary>
    /// <returns>False when the account is no longer enabled; the pending reload stops the worker.</returns>
    private async Task<bool> EnsureCurrentSettingsAsync(AccountSyncWorker worker, AccountSyncVersion version, CancellationToken cancellationToken)
    {
        if (worker.Version == version)
        {
            return true;
        }

        var accounts = await _accountService.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        if (accounts.FirstOrDefault(a => a.Id == worker.AccountId) is not { IsEnabled: true } settings)
        {
            worker.Status = worker.Status with { NextScheduledUtc = AddClamped(_time.GetUtcNow(), LoopFaultDelay) };
            return false;
        }

        worker.AdoptConnection(settings, version, _paused, _time.GetUtcNow());
        return true;
    }

    private async Task RunCycleProcessorsAsync(SyncCycleReport report, CancellationToken cancellationToken)
    {
        ISyncCycleProcessor[] processors;
        lock (_processorsGate)
        {
            processors = _cycleProcessors;
        }

        foreach (var processor in processors)
        {
            try
            {
                await processor.ProcessCycleAsync(report, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The cycle's results are still announced; the worker loop observes the cancellation itself.
                LogCycleProcessorCancelled(_logger, report.AccountId);
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogCycleProcessorFailed(_logger, report.AccountId, ex);
            }
        }
    }

    private void RemoveCycleProcessor(ISyncCycleProcessor processor)
    {
        lock (_processorsGate)
        {
            _cycleProcessors = [.. _cycleProcessors.Where(p => !ReferenceEquals(p, processor))];
        }
    }

    private async Task<CycleOutcome> ExecuteCycleAsync(AccountSyncWorker worker, CycleProgress progress, CancellationToken cancellationToken)
    {
        var settings = worker.Settings;
        var previous = worker.Status;
        var startedAt = _time.GetUtcNow();

        await PublishStatusAsync(worker, previous with
        {
            State = AccountConnectionState.Synchronizing,
            LastAttemptUtc = startedAt,
        }).ConfigureAwait(false);
        LogCycleStarted(_logger, settings.Id);

        try
        {
            var missing = new HashSet<string>(StringComparer.Ordinal);
            using (var lease = _providers.AcquireProvider(settings))
            {
                var discovered = MonitoredFolderSelection.UsesAllFolders(settings);
                IReadOnlyList<string?> scopes = discovered
                    ? await DiscoverScopesAsync(lease.Provider, settings, cancellationToken).ConfigureAwait(false)
                    : settings.MonitoredFolders.Count > 0
                        ? [.. settings.MonitoredFolders.Distinct(StringComparer.Ordinal)]
                        : [null];

                // The scope list is now authoritative for this account: folders that left the monitored set (settings
                // changed, or a discovered folder vanished) must not keep their cached messages in the account views.
                await _cache.RetainScopesAsync(settings.Id, [.. scopes.Select(f => f ?? InboxScopeId).Distinct(StringComparer.Ordinal)], cancellationToken)
                    .ConfigureAwait(false);

                foreach (var folderId in scopes)
                {
                    if (folderId is null)
                    {
                        await SynchronizeScopeAsync(lease.Provider, settings.Id, folderId, progress, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        await SynchronizeScopeAsync(lease.Provider, settings.Id, folderId, progress, cancellationToken).ConfigureAwait(false);
                    }
                    catch (MailProviderException ex) when (!discovered && ex.Category == ProviderErrorCategory.NotFound
                        && missing.Count < scopes.Count - 1)
                    {
                        // A folder the user selected no longer exists on the server (renamed, deleted, other server). The
                        // other folders are still checked and the status names the problem; only when every selected
                        // folder is missing does the cycle fail.
                        missing.Add(folderId);
                        LogSelectedFolderMissing(_logger, settings.Id);
                    }
                    catch (MailProviderException ex) when (discovered && ex.Category is (ProviderErrorCategory.NotFound
                        or ProviderErrorCategory.Protocol or ProviderErrorCategory.NotSupported))
                    {
                        // A discovered folder can be a non-selectable parent or vanish between LIST and SELECT. It must not
                        // stop the other folders; connection, authentication and throttling failures still end the cycle.
                        LogDiscoveredFolderSkipped(_logger, settings.Id, ex.Category);
                    }
                }
            }

            var completedAt = _time.GetUtcNow();
            var next = AddClamped(startedAt, EffectivePollInterval(settings));
            if (next < AddClamped(completedAt, MinimumRetryDelay))
            {
                next = AddClamped(completedAt, MinimumRetryDelay);
            }

            var status = previous with
            {
                State = _paused ? AccountConnectionState.Paused : AccountConnectionState.Idle,
                Authentication = AuthenticationStatus.Valid,
                LastAttemptUtc = startedAt,
                LastSuccessUtc = completedAt,
                NextScheduledUtc = next,
                LastError = missing.Count > 0 ? MissingFoldersNotice(missing.Count) : null,
                ConsecutiveFailures = 0,
            };
            worker.MissingFolders = missing;
            await PersistStatusAsync(worker, status).ConfigureAwait(false);
            LogCycleSucceeded(_logger, settings.Id, progress.NewlyDiscovered.Count);

            return new CycleOutcome(status, progress.ToEventArgs(settings.Id, success: true, error: null));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation (shutdown, account removal or an aborted manual refresh) is not an error.
            // Only an aborted manual refresh needs its state restored; a stopping worker is going away.
            if (!worker.Cancellation.IsCancellationRequested)
            {
                var restored = previous with
                {
                    State = _paused ? AccountConnectionState.Paused
                        : previous.ConsecutiveFailures > 0 ? AccountConnectionState.Error : AccountConnectionState.Idle,
                };
                await PersistStatusAsync(worker, restored).ConfigureAwait(false);
                RaiseStatusChanged(restored);
            }

            LogCycleCancelled(_logger, settings.Id);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = ClassifyFailure(ex, settings, previous);
            var now = _time.GetUtcNow();
            var status = previous with
            {
                State = AccountConnectionState.Error,
                Authentication = failure.Authentication,
                LastAttemptUtc = startedAt,
                NextScheduledUtc = AddClamped(now, failure.RetryDelay),
                LastError = failure.LastError,
                ConsecutiveFailures = previous.ConsecutiveFailures + 1,
            };
            await PersistStatusAsync(worker, status).ConfigureAwait(false);
            LogCycleFailed(_logger, settings.Id, failure.Category, failure.RetryDelay, status.ConsecutiveFailures, ex);

            // Messages applied before the failure are already cached and must still be reported.
            return new CycleOutcome(status, progress.ToEventArgs(settings.Id, success: false, error: failure.LastError));
        }
    }

    /// <summary>
    /// "Monitor all folders": lists the provider's folders in this cycle and returns the request folder identifiers of the
    /// monitored ones (null = inbox), bounded by <see cref="MonitoredFolderSelection.MaxFolders"/>. Falls back to the inbox
    /// when nothing qualifies.
    /// </summary>
    private async Task<IReadOnlyList<string?>> DiscoverScopesAsync(IMailProvider provider, AccountSettings settings, CancellationToken cancellationToken)
    {
        var folders = await provider.GetFoldersAsync(cancellationToken).ConfigureAwait(false);
        var selection = MonitoredFolderSelection.Select(settings, folders);
        if (selection.Truncated)
        {
            LogFolderLimitReached(_logger, settings.Id, selection.Candidates, MonitoredFolderSelection.MaxFolders);
        }

        List<string?> scopes = [.. selection.Folders.Select(f => MonitoredFolderSelection.RequestFolderId(settings, f)).Distinct()];
        if (scopes.Count == 0)
        {
            scopes.Add(null);
        }

        LogFoldersDiscovered(_logger, settings.Id, scopes.Count);
        return scopes;
    }

    /// <summary>
    /// Synchronizes one scope, following pages and recovering once from an invalid cursor. Whether the
    /// scope is still in its initial listing is read from the stored cursor (<see cref="ScopeCursor"/>)
    /// before the provider is called, and written with every page, so messages of an initial listing
    /// are recognized as such even when the listing spans several pages, cycles or failures.
    /// </summary>
    private async Task SynchronizeScopeAsync(
        IMailProvider provider,
        AccountId accountId,
        string? folderId,
        CycleProgress progress,
        CancellationToken cancellationToken)
    {
        var scopeId = folderId ?? InboxScopeId;
        var stored = await _cache.GetCursorAsync(accountId, scopeId, cancellationToken).ConfigureAwait(false);
        var (cursor, initialListingCompleted) = ScopeCursor.Decode(stored);
        var isInitialListing = !initialListingCompleted;
        if (isInitialListing)
        {
            progress.WasInitialSync = true;
        }

        var restartedAfterInvalidCursor = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPagesPerScope)
            {
                LogPageLimitReached(_logger, accountId, scopeId, MaxPagesPerScope);
                progress.HasUnfinishedInitialListing |= isInitialListing;
                break;
            }

            var request = new SyncRequest { FolderId = folderId, Cursor = cursor, InitialMessageLimit = InitialMessageLimit };
            var result = await provider.SynchronizeAsync(request, cancellationToken).ConfigureAwait(false);

            // The last page of an initial listing completes it; the marker is committed with that page.
            var toApply = result.Kind == SyncResultKind.CursorInvalid
                ? result
                : result with { NextCursor = ScopeCursor.Encode(result.NextCursor, initialListingCompleted || !result.HasMore) };
            var applied = await _cache.ApplySyncResultAsync(accountId, scopeId, toApply, cancellationToken).ConfigureAwait(false);
            progress.Add(applied.NewlyDiscovered, isInitialListing);
            progress.AddChanged(toApply.Upserts, applied.NewlyDiscovered);
            if (!isInitialListing && applied.NewlyDiscovered.Count > 0)
            {
                await MarkNewAsync(accountId, applied.NewlyDiscovered, cancellationToken).ConfigureAwait(false);
            }

            if (result.Kind == SyncResultKind.CursorInvalid)
            {
                if (restartedAfterInvalidCursor || cursor is null)
                {
                    throw new MailProviderException(
                        ProviderErrorCategory.Protocol,
                        "The server rejected the synchronization state again after a full resynchronization.");
                }

                // Controlled full resynchronization: the cache already cleared the cursor together with
                // the "initial listing completed" marker. The resync is treated as a new initial listing:
                // when the provider re-keys messages (e.g. an IMAP UIDVALIDITY change) every message is
                // "newly discovered", and announcing them would flood the user with old mail. Until the
                // resync completes (possibly across pages, cycles or failures) its discoveries follow the
                // NotifyOnInitialSync setting. Messages arriving exactly during the reset may therefore
                // not be announced; that is preferred over a notification storm (spec 8.4).
                LogCursorInvalid(_logger, accountId, scopeId);
                restartedAfterInvalidCursor = true;
                cursor = null;
                initialListingCompleted = false;
                isInitialListing = true;
                progress.WasInitialSync = true;
                continue;
            }

            if (!result.HasMore)
            {
                break;
            }

            if (result.NextCursor is null || result.NextCursor == cursor)
            {
                throw new MailProviderException(
                    ProviderErrorCategory.Protocol,
                    "The server reported more changes without a usable continuation cursor.");
            }

            cursor = result.NextCursor;
        }
    }
    /// <summary>
    /// Flags messages discovered after a scope's initial listing as new (PopMan semantics; existing mailbox content found by
    /// an initial listing or a resynchronization is never new). A failure only loses the "new" marker, so it is logged and
    /// does not fail the cycle, whose changes are already committed.
    /// </summary>
    private async Task MarkNewAsync(AccountId accountId, IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        try
        {
            await _cache.MarkNewAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogMarkNewFailed(_logger, accountId, keys.Count, ex);
        }
    }

    private static string MissingFoldersNotice(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{ProviderErrorCategory.NotFound}: {count} selected folder(s) do not exist on the server.");

    /// <summary>
    /// True when the last check succeeded, but at least one folder the user selected does not exist on the server
    /// (<see cref="AccountRuntimeStatus.LastError"/> then holds a notice instead of a failure).
    /// </summary>
    public static bool HasMissingFolders(AccountRuntimeStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status is { ConsecutiveFailures: 0, State: not AccountConnectionState.Error }
            && TryParseLastError(status.LastError, out var category, out _)
            && category == ProviderErrorCategory.NotFound;
    }

    private FailureDecision ClassifyFailure(Exception exception, AccountSettings settings, AccountRuntimeStatus previous)
    {
        var (category, message, retryAfter) = exception switch
        {
            MailProviderException provider => (provider.Category, provider.Message, provider.RetryAfter),
            TokenAcquisitionException token => token.Kind switch
            {
                TokenFailureKind.InteractionRequired or TokenFailureKind.ConsentRequired or TokenFailureKind.Revoked =>
                    (ProviderErrorCategory.AuthenticationFailed, "Sign-in is required.", (TimeSpan?)null),
                TokenFailureKind.PolicyBlocked => (ProviderErrorCategory.PolicyBlocked, "Sign-in is blocked by policy.", null),
                TokenFailureKind.NotConfigured => (ProviderErrorCategory.Configuration, "OAuth is not configured for this account.", null),
                TokenFailureKind.Network => (ProviderErrorCategory.Network, "The sign-in service could not be reached.", null),
                _ => (ProviderErrorCategory.Unknown, "Token acquisition failed.", null),
            },
            SecretStoreException => (ProviderErrorCategory.CredentialStoreUnavailable, "The credential store is unavailable.", null),

            // Arbitrary exception messages may contain server text; only the type name is reported.
            _ => (ProviderErrorCategory.Unknown, $"Unexpected error ({exception.GetType().Name}).", null),
        };

        var failures = previous.ConsecutiveFailures + 1;
        TimeSpan delay;
        var authentication = previous.Authentication;
        switch (category)
        {
            case ProviderErrorCategory.AuthenticationFailed:
            case ProviderErrorCategory.PolicyBlocked:
            case ProviderErrorCategory.CredentialStoreUnavailable:
            case ProviderErrorCategory.TlsFailure:
            case ProviderErrorCategory.Configuration:
                // Retrying will not help until the user acts; do not hammer the server.
                var interval = EffectivePollInterval(settings);
                delay = interval > NonRetryableFailureDelay ? interval : NonRetryableFailureDelay;
                authentication = category switch
                {
                    ProviderErrorCategory.AuthenticationFailed => AuthenticationStatus.InteractionRequired,
                    ProviderErrorCategory.PolicyBlocked => AuthenticationStatus.BlockedByPolicy,
                    ProviderErrorCategory.CredentialStoreUnavailable => AuthenticationStatus.CredentialStoreUnavailable,
                    _ => AuthenticationStatus.Unknown,
                };
                break;

            default:
                delay = ComputeBackoff(failures, _jitter());
                if (retryAfter is { } serverDelay && serverDelay > delay)
                {
                    // Server values are untrusted: a huge Retry-After must neither overflow the
                    // schedule nor silently suspend the account for days.
                    delay = serverDelay < MaxServerRetryDelay ? serverDelay : MaxServerRetryDelay;
                }

                break;
        }

        return new FailureDecision(category, delay, authentication, FormatLastError(category, message));
    }

    /// <summary>Exponential backoff with full jitter: uniform in [0, min(cap, base * 2^(n-1))], floored.</summary>
    internal static TimeSpan ComputeBackoff(int consecutiveFailures, double jitter)
    {
        var exponent = Math.Clamp(consecutiveFailures - 1, 0, 20);
        var ceilingTicks = Math.Min(BackoffCap.Ticks, BackoffBase.Ticks * (1L << exponent));
        var delay = TimeSpan.FromTicks((long)(ceilingTicks * Math.Clamp(jitter, 0d, 1d)));
        return delay < MinimumRetryDelay ? MinimumRetryDelay : delay;
    }

    internal static string FormatLastError(ProviderErrorCategory category, string message)
    {
        var sanitized = new string([.. message.Where(c => !char.IsControl(c))]).Trim();
        if (sanitized.Length > MaxLastErrorLength)
        {
            sanitized = sanitized[..MaxLastErrorLength] + "…";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{category}: {sanitized}");
    }

    /// <summary>
    /// Splits a <see cref="AccountRuntimeStatus.LastError"/> written by this class ("Category: detail")
    /// into its category, which the UI maps to a localized message, and the sanitized, untranslated
    /// detail, which is only suitable as secondary diagnostic text.
    /// </summary>
    /// <returns>False when the text does not start with a known category name.</returns>
    public static bool TryParseLastError(string? lastError, out ProviderErrorCategory category, out string detail)
    {
        category = ProviderErrorCategory.Unknown;
        detail = string.Empty;
        if (string.IsNullOrEmpty(lastError))
        {
            return false;
        }

        var separator = lastError.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        // Only enum names are accepted; numeric text such as "5" would otherwise parse as well.
        var name = lastError[..separator];
        if (!name.All(char.IsAsciiLetter)
            || !Enum.TryParse(name, ignoreCase: false, out category)
            || !Enum.IsDefined(category))
        {
            category = ProviderErrorCategory.Unknown;
            return false;
        }

        detail = lastError[(separator + 1)..].Trim();
        return true;
    }

    /// <summary>Adds without overflowing: the result saturates at <see cref="DateTimeOffset.MaxValue"/>.</summary>
    internal static DateTimeOffset AddClamped(DateTimeOffset value, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return value;
        }

        return DateTimeOffset.MaxValue - value <= delay ? DateTimeOffset.MaxValue : value + delay;
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private async Task PublishStatusAsync(AccountSyncWorker worker, AccountRuntimeStatus status)
    {
        await PersistStatusAsync(worker, status).ConfigureAwait(false);
        RaiseStatusChanged(status);
    }

    private Task PersistStatusAsync(AccountSyncWorker worker, AccountRuntimeStatus status)
    {
        worker.Status = status;
        return PersistStatusCoreAsync(status);
    }

    private async Task PersistStatusCoreAsync(AccountRuntimeStatus status)
    {
        try
        {
            // Not cancellable: a status write is short and must reflect what actually happened.
            await _cache.SetStatusAsync(status, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogStatusPersistFailed(_logger, status.AccountId, ex);
        }
    }

    private void RaiseStatusChanged(AccountRuntimeStatus status) =>
        SafeEventInvoker.Raise(StatusChanged, this, new AccountStatusChangedEventArgs { Status = status }, _logger, nameof(StatusChanged));

    private sealed record CycleOutcome(AccountRuntimeStatus Status, SyncCompletedEventArgs? Completed);

    private sealed class CycleProcessorRegistration(SyncCoordinator owner, ISyncCycleProcessor processor) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.RemoveCycleProcessor(processor);
            }
        }
    }

    /// <summary>What a cycle has committed so far; survives failures and cancellation of the cycle.</summary>
    private sealed class CycleProgress
    {
        /// <summary>Upper bound of changed (re-reported) messages tracked per cycle for cycle processors.</summary>
        private const int MaxChangedTracked = 5000;

        private readonly List<MessageKey> _initial = [];
        private readonly HashSet<MessageKey> _changed = [];

        public List<MessageKey> NewlyDiscovered { get; } = [];

        /// <summary>Set before the provider is called for a scope that is in its initial listing.</summary>
        public bool WasInitialSync { get; set; }

        /// <summary>The account was switched to another mailbox, which this cycle lists for the first time.</summary>
        public bool IsListingAfterReset { get; set; }

        /// <summary>An initial listing stopped at the page limit and continues in the next cycle.</summary>
        public bool HasUnfinishedInitialListing { get; set; }

        public void Add(IReadOnlyList<MessageKey> discovered, bool initialListing)
        {
            NewlyDiscovered.AddRange(discovered);
            if (initialListing)
            {
                _initial.AddRange(discovered);
            }
        }

        public void AddChanged(IReadOnlyList<MessageSummary> upserts, IReadOnlyList<MessageKey> discovered)
        {
            if (upserts.Count == 0 || _changed.Count >= MaxChangedTracked)
            {
                return;
            }

            var isNew = discovered.Count == 0 ? null : discovered.ToHashSet();
            foreach (var summary in upserts)
            {
                if (_changed.Count >= MaxChangedTracked)
                {
                    break;
                }

                if (isNew is null || !isNew.Contains(summary.Key))
                {
                    _changed.Add(summary.Key);
                }
            }
        }

        public SyncCycleReport ToReport(AccountId accountId, bool success)
        {
            var discovered = NewlyDiscovered.ToHashSet();
            return new SyncCycleReport
            {
                AccountId = accountId,
                Success = success,
                NewlyDiscovered = [.. NewlyDiscovered],
                DiscoveredByInitialSync = [.. _initial],
                Changed = [.. _changed.Where(k => !discovered.Contains(k))],
            };
        }

        public SyncCompletedEventArgs ToEventArgs(AccountId accountId, bool success, string? error) => new()
        {
            AccountId = accountId,
            Success = success,
            NewlyDiscovered = [.. NewlyDiscovered],
            DiscoveredByInitialSync = [.. _initial],
            WasInitialSync = WasInitialSync,
            IsListingAfterReset = IsListingAfterReset,
            Error = error,
        };
    }

    private sealed record FailureDecision(
        ProviderErrorCategory Category,
        TimeSpan RetryDelay,
        AuthenticationStatus Authentication,
        string LastError);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Flagging {Count} newly discovered message(s) of account {AccountId} as new failed.")]
    private static partial void LogMarkNewFailed(ILogger logger, AccountId accountId, int count, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Background synchronization paused.")]
    private static partial void LogPaused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Background synchronization resumed.")]
    private static partial void LogResumed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Refresh request for account {AccountId} (null = all) ignored: no enabled account worker.")]
    private static partial void LogRefreshIgnored(ILogger logger, AccountId? accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Accounts reloaded: {Enabled} enabled, {Added} started, {Removed} stopped.")]
    private static partial void LogReloaded(ILogger logger, int enabled, int added, int removed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reloading the account list failed.")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loading the persisted status of account {AccountId} failed.")]
    private static partial void LogStatusLoadFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Persisting the status of account {AccountId} failed.")]
    private static partial void LogStatusPersistFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Mail provider of account {AccountId} released after a connection setting changed.")]
    private static partial void LogProviderReleasedAfterChange(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cached data of removed account {AccountId} deleted after its worker stopped.")]
    private static partial void LogRemovedAccountDataDeleted(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting cached data of removed account {AccountId} after its worker stopped failed.")]
    private static partial void LogRemovedAccountDataDeleteFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing the mail provider of account {AccountId} failed.")]
    private static partial void LogProviderReleaseFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sync worker for account {AccountId} started.")]
    private static partial void LogWorkerStarted(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Sync worker for account {AccountId} stopped.")]
    private static partial void LogWorkerStopped(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync worker loop of account {AccountId} faulted; continuing after a delay.")]
    private static partial void LogWorkerLoopFault(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Synchronization of account {AccountId} started.")]
    private static partial void LogCycleStarted(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Synchronization of account {AccountId} succeeded ({NewMessages} new message(s)).")]
    private static partial void LogCycleSucceeded(ILogger logger, AccountId accountId, int newMessages);

    [LoggerMessage(Level = LogLevel.Information, Message = "Synchronization of account {AccountId} restarts: its connection settings changed.")]
    private static partial void LogCycleSuperseded(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Synchronization of account {AccountId} cancelled.")]
    private static partial void LogCycleCancelled(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Synchronization of account {AccountId} failed ({Category}); retry in {RetryDelay} (failure #{Failures}).")]
    private static partial void LogCycleFailed(ILogger logger, AccountId accountId, ProviderErrorCategory category, TimeSpan retryDelay, int failures, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Synchronization cursor of account {AccountId}, scope {ScopeId} is invalid; performing a full resynchronization.")]
    private static partial void LogCursorInvalid(ILogger logger, AccountId accountId, string scopeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Account {AccountId}: waiting up to {MaxWait} for push notifications.")]
    private static partial void LogPushWaiting(ILogger logger, AccountId accountId, TimeSpan maxWait);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Account {AccountId}: the server reported changes; synchronizing now.")]
    private static partial void LogPushReceived(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: waiting for push notifications failed; polling continues on schedule.")]
    private static partial void LogPushFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Account {AccountId}: no provider for push notifications; polling on schedule.")]
    private static partial void LogPushUnavailable(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: {Candidates} folders qualify for monitoring; only the first {Limit} are monitored.")]
    private static partial void LogFolderLimitReached(ILogger logger, AccountId accountId, int candidates, int limit);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Account {AccountId}: monitoring {Count} discovered folder(s).")]
    private static partial void LogFoldersDiscovered(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId}: a discovered folder was skipped in this cycle ({Category}).")]
    private static partial void LogDiscoveredFolderSkipped(ILogger logger, AccountId accountId, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}: a selected folder does not exist on the server and was skipped.")]
    private static partial void LogSelectedFolderMissing(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {AccountId}, scope {ScopeId}: page limit {PageLimit} reached; continuing in the next cycle.")]
    private static partial void LogPageLimitReached(ILogger logger, AccountId accountId, string scopeId, int pageLimit);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Post-cycle processing of account {AccountId} was cancelled.")]
    private static partial void LogCycleProcessorCancelled(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Post-cycle processing of account {AccountId} failed.")]
    private static partial void LogCycleProcessorFailed(ILogger logger, AccountId accountId, Exception exception);
}
