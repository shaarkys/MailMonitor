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
    private volatile OAuthRegistrySnapshot _snapshot;

    public OAuthProviderRegistry(OAuthRegistryLoader loader, AppConfiguration? initialConfiguration = null)
    {
        ArgumentNullException.ThrowIfNull(loader);
        _loader = loader;
        _snapshot = loader.LoadWithOrigins(initialConfiguration);
    }

    public IReadOnlyList<OAuthProviderRegistration> Registrations => _snapshot.Registrations;

    /// <summary>The current registrations with the layer each one came from (one consistent snapshot).</summary>
    public OAuthRegistrySnapshot Snapshot => _snapshot;

    /// <summary>The layer that supplied <paramref name="registrationId"/>; null when the registry does not contain it.</summary>
    public OAuthRegistrationOrigin? GetOrigin(string registrationId) =>
        !string.IsNullOrWhiteSpace(registrationId) && _snapshot.Origins.TryGetValue(registrationId, out var origin) ? origin : null;

    /// <summary>Raised after <see cref="Reload"/> replaced the snapshot.</summary>
    public event EventHandler? Reloaded;

    /// <summary>Rebuilds the registry including the configuration's advanced-mode registrations.</summary>
    public void Reload(AppConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _snapshot = _loader.LoadWithOrigins(configuration);
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    public OAuthProviderRegistration? Find(string registrationId)
    {
        if (string.IsNullOrWhiteSpace(registrationId))
        {
            return null;
        }

        return _snapshot.Registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase));
    }

    public OAuthProviderRegistration? FindByEmailDomain(string emailAddress)
    {
        var domain = ExtractDomain(emailAddress);
        if (domain is null)
        {
            return null;
        }

        return _snapshot.Registrations.FirstOrDefault(r => r.EmailDomains.Contains(domain, StringComparer.OrdinalIgnoreCase));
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
