using MailMonitor.Core.Authentication;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>
/// Hosts that receive requests or tokens for a registration, for display before an advanced-mode sign-in
/// (authentication amendment: "clearly identify the provider host receiving the request").
/// </summary>
/// <param name="AuthorizationHost">Host of the authorization (sign-in) page: the MSAL authority host or the authorization endpoint host.</param>
/// <param name="TokenHost">Host that issues tokens (MSAL: the authority host).</param>
/// <param name="RevocationHost">Host of the revocation endpoint, if any.</param>
/// <param name="ResourceHosts">Every host that may receive the registration's access tokens, without duplicates.</param>
public sealed record OAuthRecipientHosts(
    string? AuthorizationHost,
    string? TokenHost,
    string? RevocationHost,
    IReadOnlyList<string> ResourceHosts);

/// <summary>
/// Public validation and inspection of registry entries for the advanced-settings UI, applying the same rules as the
/// registry loader (<see cref="OAuthRegistryLoader"/>): structure and https/redirect/host rules, unique identifiers and
/// the genuine-authorization-server rule for hosts of built-in registrations.
/// </summary>
public static class OAuthRegistrationInspector
{
    /// <summary>
    /// Validates a user-defined (advanced) registration against the current registry. Returns null when the entry
    /// would be accepted by the loader, otherwise a reason that contains no secrets.
    /// </summary>
    /// <param name="candidate">The registration as it would be stored in <c>customOAuthRegistrations</c>.</param>
    /// <param name="existing">The current registry entries (built-ins and other registrations).</param>
    public static string? ValidateCustom(OAuthProviderRegistration candidate, IReadOnlyList<OAuthProviderRegistration> existing)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(existing);

        var redirectUris = new List<Uri>();
        foreach (var uri in candidate.RedirectUris ?? [])
        {
            if (!TryResolveBrokerPlaceholder(uri, candidate.ClientId, out var resolvedUri))
            {
                return "a redirect URI is empty or not an absolute URI";
            }

            if (resolvedUri is not null)
            {
                redirectUris.Add(resolvedUri);
            }
        }

        var resolved = candidate with { IsBuiltIn = false, RedirectUris = redirectUris };

        if (existing.Any(r => string.Equals(r.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return "the identifier is already used by another registration";
        }

        return OAuthRegistrationValidator.Validate(resolved)
            ?? OAuthRegistrationValidator.ValidateAgainstBuiltIns(resolved, existing.Where(r => r.IsBuiltIn));
    }

    /// <summary>
    /// Host of the page where the user signs in: the MSAL authority host for <see cref="OAuthClientKind.Msal"/>,
    /// otherwise the authorization endpoint host. Null when the registration has neither. Lower case.
    /// </summary>
    public static string? GetAuthorizationHost(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return registration.ClientKind == OAuthClientKind.Msal
            ? AuthorityHost(registration)
            : registration.AuthorizationEndpoint?.IdnHost.ToLowerInvariant();
    }

    /// <summary>Host that issues tokens: the MSAL authority host or the token endpoint host. Lower case or null.</summary>
    public static string? GetTokenHost(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return registration.ClientKind == OAuthClientKind.Msal
            ? AuthorityHost(registration)
            : registration.TokenEndpoint?.IdnHost.ToLowerInvariant();
    }

    /// <summary>All hosts that receive requests or tokens for <paramref name="registration"/>.</summary>
    public static OAuthRecipientHosts DescribeRecipients(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var resourceHosts = registration.Resources
            .SelectMany(r => r.AllowedHosts)
            .Select(h => h.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new OAuthRecipientHosts(
            GetAuthorizationHost(registration),
            GetTokenHost(registration),
            registration.RevocationEndpoint?.IdnHost.ToLowerInvariant(),
            resourceHosts);
    }

    private static string? AuthorityHost(OAuthProviderRegistration registration) =>
        Uri.TryCreate(registration.Authority, UriKind.Absolute, out var authority) ? authority.IdnHost.ToLowerInvariant() : null;

    // Same substitution as the loader: "{clientId}" is replaced; without a client ID such a URI is omitted (resolved = null).
    private static bool TryResolveBrokerPlaceholder(Uri? uri, string? clientId, out Uri? resolved)
    {
        resolved = null;
        if (uri is null)
        {
            return false;
        }

        var text = uri.OriginalString;
        var escaped = Uri.EscapeDataString(OAuthRegistryLoader.ClientIdPlaceholder);
        if (!text.Contains(OAuthRegistryLoader.ClientIdPlaceholder, StringComparison.Ordinal)
            && !text.Contains(escaped, StringComparison.OrdinalIgnoreCase))
        {
            resolved = uri;
            return true;
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            return true;
        }

        text = text.Replace(OAuthRegistryLoader.ClientIdPlaceholder, clientId, StringComparison.Ordinal)
            .Replace(escaped, clientId, StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(text, UriKind.Absolute, out resolved);
    }
}
