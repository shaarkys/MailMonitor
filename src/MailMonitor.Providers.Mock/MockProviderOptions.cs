namespace MailMonitor.Providers.Mock;

/// <summary>Options of the mock provider.</summary>
public sealed record MockProviderOptions
{
    /// <summary>
    /// Delay added to every mailbox call (measured with the injected <see cref="TimeProvider"/>) to make
    /// progress indicators visible in demos. Zero (the default) disables it.
    /// </summary>
    public TimeSpan SimulatedLatency { get; init; } = TimeSpan.Zero;
}
