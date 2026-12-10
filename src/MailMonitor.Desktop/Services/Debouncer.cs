namespace MailMonitor.Desktop.Services;

/// <summary>
/// Runs an action once a burst of triggers has been quiet for <c>delay</c>. Each trigger cancels the
/// pending run. Timing uses the injected <see cref="TimeProvider"/> so tests can drive it.
/// </summary>
internal sealed class Debouncer : IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _delay;
    private readonly Func<CancellationToken, Task> _action;
    private readonly Action<Exception> _onError;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _pending;
    private bool _disposed;

    public Debouncer(TimeProvider timeProvider, TimeSpan delay, Func<CancellationToken, Task> action, Action<Exception> onError)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(onError);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        _timeProvider = timeProvider;
        _delay = delay;
        _action = action;
        _onError = onError;
    }

    /// <summary>The most recently scheduled run (for tests and orderly shutdown).</summary>
    public Task LastRun { get; private set; } = Task.CompletedTask;

    public void Trigger()
    {
        CancellationTokenSource current;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            CancelPending();
            current = new CancellationTokenSource();
            _pending = current;
            LastRun = RunAsync(current.Token);
        }
    }

    /// <summary>Cancels a scheduled run that has not started its action yet.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            CancelPending();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CancelPending();
        }
    }

    private void CancelPending()
    {
        if (_pending is { } pending)
        {
            pending.Cancel();
            pending.Dispose();
            _pending = null;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_delay > TimeSpan.Zero)
            {
                await Task.Delay(_delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            await _action(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer trigger.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onError(ex);
        }
    }
}
