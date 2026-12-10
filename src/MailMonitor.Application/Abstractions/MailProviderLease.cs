using MailMonitor.Core.Providers;

namespace MailMonitor.Application.Abstractions;

/// <summary>
/// A caller's claim on a live <see cref="IMailProvider"/> handed out by <see cref="IMailProviderRegistry"/>. While at
/// least one lease on an instance is open, the registry never disposes that instance: a replaced or released provider
/// is disposed only after its last lease has been disposed. Dispose the lease as soon as the provider call (including
/// awaited work) has finished, and do not use <see cref="Provider"/> afterwards. Disposing twice has no effect.
/// </summary>
public sealed class MailProviderLease : IDisposable
{
    private Action? _onDispose;

    /// <summary>Creates a lease. <paramref name="onDispose"/> runs once, on the first <see cref="Dispose"/>.</summary>
    public MailProviderLease(IMailProvider provider, Action? onDispose = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Provider = provider;
        _onDispose = onDispose;
    }

    public IMailProvider Provider { get; }

    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}
