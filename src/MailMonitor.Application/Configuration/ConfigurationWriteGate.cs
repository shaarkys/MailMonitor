namespace MailMonitor.Application.Configuration;

/// <summary>
/// Process-wide gate for load-modify-save sequences on the configuration store. Every component that
/// rewrites part of the configuration (the account service, the desktop's settings and layout
/// updater) must hold it from the load until the save completes; otherwise two overlapping sequences
/// read the same file and the later save silently drops the other's change. Registered as a singleton.
/// </summary>
public sealed class ConfigurationWriteGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>Waits until no other load-modify-save sequence is running.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    /// <summary>Ends the sequence started by <see cref="WaitAsync"/>.</summary>
    public void Release() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}
