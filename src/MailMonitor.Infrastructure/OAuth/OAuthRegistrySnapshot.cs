using MailMonitor.Core.Authentication;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>Which registry layer supplied an accepted registration (for display in the advanced settings).</summary>
public enum OAuthRegistrationOrigin
{
    /// <summary>Shipped with the application, without a client identity from a file.</summary>
    BuiltIn = 0,

    /// <summary>A built-in entry whose client identity comes from the release file next to the executable.</summary>
    ReleaseFile = 1,

    /// <summary>A built-in entry whose client identity comes from, or an entry added by, the developer-local file.</summary>
    DeveloperFile = 2,

    /// <summary>A user-defined (advanced mode) registration from the configuration.</summary>
    User = 3,
}

/// <summary>The merged registry together with the origin of every accepted registration.</summary>
/// <param name="Registrations">Accepted registrations in registry order.</param>
/// <param name="Origins">Origin per registration identifier (case-insensitive).</param>
public sealed record OAuthRegistrySnapshot(
    IReadOnlyList<OAuthProviderRegistration> Registrations,
    IReadOnlyDictionary<string, OAuthRegistrationOrigin> Origins);
