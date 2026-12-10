using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Sync;

/// <summary>
/// Per-account state of the <see cref="SyncCoordinator"/>: current settings, the gate that prevents
/// overlapping cycles, the background loop and the wake-up signal used by pause/resume/reload.
/// </summary>
internal sealed class AccountSyncWorker : IDisposable
{
    private readonly Lock _gate = new();
    private AccountSettings _settings;
    private AccountRuntimeStatus _status;
    private TaskCompletionSource _wake = NewWakeSource();

    public AccountSyncWorker(AccountSettings settings, AccountRuntimeStatus status, CancellationToken lifetimeToken)
    {
        _settings = settings;
        _status = status;
        Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
    }

    public AccountId AccountId => Settings.Id;

    public AccountSettings Settings
    {
        get { lock (_gate) { return _settings; } }
        set { lock (_gate) { _settings = value; } }
    }

    public AccountRuntimeStatus Status
    {
        get { lock (_gate) { return _status; } }
        set { lock (_gate) { _status = value; } }
    }

    /// <summary>Held for the whole duration of a cycle; guarantees no overlapping jobs for the account.</summary>
    public SemaphoreSlim CycleGate { get; } = new(1, 1);

    /// <summary>Cancelled when the worker is stopped (account removed/disabled) or the coordinator shuts down.</summary>
    public CancellationTokenSource Cancellation { get; }

    /// <summary>The background loop; null until the coordinator is running.</summary>
    public Task? Loop { get; set; }

    /// <summary>True while the loop has published the Paused state and not yet restored it.</summary>
    public bool PausedPublished { get; set; }

    /// <summary>Wakes the loop so it re-evaluates pause state and the schedule.</summary>
    public void Wake()
    {
        lock (_gate)
        {
            _wake.TrySetResult();
        }
    }

    /// <summary>Waits until <paramref name="delay"/> elapsed or <see cref="Wake"/> was called.</summary>
    public async Task WaitAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        Task wakeTask;
        lock (_gate)
        {
            wakeTask = _wake.Task;
        }

        using (var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var delayTask = delay == Timeout.InfiniteTimeSpan
                ? Task.Delay(Timeout.InfiniteTimeSpan, delayCancellation.Token)
                : Task.Delay(delay, timeProvider, delayCancellation.Token);
            await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
            await delayCancellation.CancelAsync().ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (_wake.Task.IsCompleted)
            {
                _wake = NewWakeSource();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        Cancellation.Dispose();
        CycleGate.Dispose();
    }

    private static TaskCompletionSource NewWakeSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
