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
    private AccountSyncVersion _version;
    private TaskCompletionSource _wake = NewWakeSource();
    private IReadOnlySet<string> _missingFolders = new HashSet<string>(StringComparer.Ordinal);

    public AccountSyncWorker(AccountSettings settings, AccountRuntimeStatus status, AccountSyncVersion version, CancellationToken lifetimeToken)
    {
        _settings = settings;
        _status = status;
        _version = version;
        Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
    }

    public AccountId AccountId => Settings.Id;

    public AccountSettings Settings
    {
        get { lock (_gate) { return _settings; } }
    }

    /// <summary>The <see cref="AccountSyncGate"/> version <see cref="Settings"/> belong to.</summary>
    public AccountSyncVersion Version
    {
        get { lock (_gate) { return _version; } }
    }

    /// <summary>
    /// Replaces the settings by ones read at <paramref name="version"/> or later. Returns false, without changing anything,
    /// when the worker already has settings of a newer version.
    /// </summary>
    public bool TryUpdateSettings(AccountSettings settings, AccountSyncVersion version)
    {
        lock (_gate)
        {
            if (version.Connection < _version.Connection)
            {
                return false;
            }

            _settings = settings;
            return true;
        }
    }

    /// <summary>
    /// Takes over the settings of a newer connection and schedules a cycle now. After a mailbox reset the previous status
    /// belongs to another mailbox and is dropped. Call only while no cycle runs. Returns false when nothing was newer.
    /// </summary>
    public bool AdoptConnection(AccountSettings settings, AccountSyncVersion version, bool paused, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (version.Connection <= _version.Connection)
            {
                return false;
            }

            _status = version.Mailbox != _version.Mailbox
                ? new AccountRuntimeStatus
                {
                    AccountId = settings.Id,
                    State = paused ? AccountConnectionState.Paused : AccountConnectionState.Idle,
                    NextScheduledUtc = now,
                }
                : _status with { NextScheduledUtc = now, ConsecutiveFailures = 0 };
            _settings = settings;
            _version = version;
            return true;
        }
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

    /// <summary>Selected folders the last successful cycle did not find on the server; replaced as a whole.</summary>
    public IReadOnlySet<string> MissingFolders
    {
        get { lock (_gate) { return _missingFolders; } }
        set { lock (_gate) { _missingFolders = value; } }
    }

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
