using MailMonitor.Core.Platform;

namespace MailMonitor.Authentication.Google;

/// <summary>
/// Opens the Google authorization URL in the user's system browser (RFC 8252 §6: external user-agent only, never an
/// embedded web view). The desktop layer may replace the default implementation.
/// </summary>
public interface IBrowserLauncher
{
    /// <summary>Opens <paramref name="authorizationUri"/>; returns false when no browser could be started.</summary>
    Task<bool> OpenAsync(Uri authorizationUri, CancellationToken cancellationToken);
}

/// <summary>Default <see cref="IBrowserLauncher"/> that delegates to the platform <see cref="IExternalLauncher"/>.</summary>
public sealed class ExternalLauncherBrowserLauncher : IBrowserLauncher
{
    private readonly IExternalLauncher _launcher;

    public ExternalLauncherBrowserLauncher(IExternalLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
    }

    public Task<bool> OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        if (authorizationUri.Scheme != Uri.UriSchemeHttps)
        {
            return Task.FromResult(false);
        }

        return _launcher.OpenUrlAsync(authorizationUri, cancellationToken);
    }
}
