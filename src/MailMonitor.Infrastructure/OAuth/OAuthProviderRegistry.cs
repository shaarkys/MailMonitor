using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>
/// Thread-safe, immutable-snapshot implementation of <see cref="IOAuthProviderRegistry"/>.
/// The registry is built at startup from the built-in and file layers. Because advanced-mode
/// registrations live in the configuration, the host must call <see cref="Reload"/> after the
/// configuration is loaded and after every change that is saved; readers always see either the
/// previous or the new complete snapshot.
/// </summary>
public sealed class OAuthProviderRegistry : IOAuthProviderRegistry
{
    private readonly OAuthRegistryLoader _loader;
    private volatile IReadOnlyList<OAuthProviderRegistration> _registrations;

    public OAuthProviderRegistry(OAuthRegistryLoader loader, AppConfiguration? initialConfiguration = null)
    {
        ArgumentNullException.ThrowIfNull(loader);
        _loader = loader;
        _registrations = loader.Load(initialConfiguration);
    }

    public IReadOnlyList<OAuthProviderRegistration> Registrations => _registrations;

    /// <summary>Raised after <see cref="Reload"/> replaced the snapshot.</summary>
    public event EventHandler? Reloaded;

    /// <summary>Rebuilds the registry including the configuration's advanced-mode registrations.</summary>
    public void Reload(AppConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _registrations = _loader.Load(configuration);
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    public OAuthProviderRegistration? Find(string registrationId)
    {
        if (string.IsNullOrWhiteSpace(registrationId))
        {
            return null;
        }

        return _registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase));
    }

    public OAuthProviderRegistration? FindByEmailDomain(string emailAddress)
    {
        var domain = ExtractDomain(emailAddress);
        if (domain is null)
        {
            return null;
        }

        return _registrations.FirstOrDefault(r => r.EmailDomains.Contains(domain, StringComparer.OrdinalIgnoreCase));
    }

    internal static string? ExtractDomain(string? emailAddress)
    {
        if (string.IsNullOrWhiteSpace(emailAddress))
        {
            return null;
        }

        var trimmed = emailAddress.Trim();
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return null;
        }

        var domain = trimmed[(at + 1)..].TrimEnd('.').ToLowerInvariant();
        return domain.Length == 0 ? null : domain;
    }
}
