using System.Text.RegularExpressions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Infrastructure.OAuth;

/// <summary>
/// Structural and security validation of registry entries. Entries come from files and user input,
/// so every rule here is a guard against sending authorization codes or tokens to the wrong place:
/// endpoints must be https, redirects must be loopback (or the WAM broker URI), and token audiences
/// are bound to exact, lower-case DNS host names.
/// </summary>
internal static partial class OAuthRegistrationValidator
{
    public const string BrokerScheme = "ms-appx-web";
    public const string BrokerHost = "microsoft.aad.brokerplugin";

    private const int MaxScopeLength = 512;
    private const int MaxDisplayNameLength = 100;

    /// <summary>Returns null when valid, otherwise a log-safe reason.</summary>
    public static string? Validate(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        if (!IsValidId(registration.Id))
        {
            return "the identifier must be 1-64 lower-case letters, digits, '.', '_' or '-'";
        }

        if (string.IsNullOrWhiteSpace(registration.DisplayName) || registration.DisplayName.Length > MaxDisplayNameLength)
        {
            return "the display name is missing or too long";
        }

        if (!Enum.IsDefined(registration.ClientKind))
        {
            return "the client kind is unknown";
        }

        if (registration.AccountTypes == OAuthAccountTypes.None || (registration.AccountTypes & ~OAuthAccountTypes.Both) != 0)
        {
            return "the account types are invalid";
        }

        if (registration.ClientId is not null && !ClientIdPattern().IsMatch(registration.ClientId))
        {
            return "the client ID contains unsupported characters";
        }

        if (registration.Tenant is not null && !TenantPattern().IsMatch(registration.Tenant))
        {
            return "the tenant contains unsupported characters";
        }

        foreach (var (name, endpoint) in new[]
        {
            ("authorization endpoint", registration.AuthorizationEndpoint),
            ("token endpoint", registration.TokenEndpoint),
            ("revocation endpoint", registration.RevocationEndpoint),
        })
        {
            if (endpoint is not null && !IsSecureEndpoint(endpoint))
            {
                return $"the {name} must be an absolute https URL";
            }
        }

        if (registration.Authority is not null
            && !(Uri.TryCreate(registration.Authority, UriKind.Absolute, out var authority) && IsSecureEndpoint(authority)))
        {
            return "the authority must be an absolute https URL";
        }

        switch (registration.ClientKind)
        {
            case OAuthClientKind.Msal:
                if (registration.Authority is null)
                {
                    return "an MSAL registration requires an https authority";
                }

                if (!string.IsNullOrEmpty(registration.ClientSecret))
                {
                    return "an MSAL public client must not carry a client secret";
                }

                if (!IsMicrosoftAuthority(registration.Authority))
                {
                    return $"an MSAL authority must be https://{MicrosoftAuthorityHost}/<tenant> (Microsoft Entra global cloud)";
                }

                break;

            case OAuthClientKind.NativeAppPkce:
                if (registration.AuthorizationEndpoint is null || registration.TokenEndpoint is null)
                {
                    return "a native-app registration requires authorization and token endpoints";
                }

                break;
        }

        if (registration.RedirectUris is null || registration.RedirectUris.Count == 0)
        {
            return "at least one redirect URI is required";
        }

        var hasLoopback = false;
        foreach (var redirect in registration.RedirectUris)
        {
            if (redirect is null)
            {
                return "a redirect URI is empty";
            }

            if (IsLoopbackRedirect(redirect))
            {
                hasLoopback = true;
            }
            else if (!(registration.ClientKind == OAuthClientKind.Msal && IsBrokerRedirect(redirect, registration.ClientId)))
            {
                return "redirect URIs must be http loopback URIs (127.0.0.1, [::1], localhost) or the WAM broker URI";
            }
        }

        if (!hasLoopback)
        {
            return "a loopback redirect URI is required";
        }

        return ValidateResources(registration.Resources) ?? ValidateEmailDomains(registration.EmailDomains);
    }

    /// <summary>
    /// Token-audience rule for entries that are not built-in (checklist T3): an entry that would obtain tokens for a
    /// host served by a built-in registration (for example outlook.office365.com or imap.gmail.com) must use that
    /// built-in's genuine authorization server (same client kind, same authorization and token hosts). Otherwise a
    /// custom authorization server could mint tokens that the application sends to Microsoft or Google hosts, or a
    /// lookalike entry could make the UI present a foreign server as Microsoft/Google. Returns null when allowed.
    /// </summary>
    public static string? ValidateAgainstBuiltIns(OAuthProviderRegistration candidate, IEnumerable<OAuthProviderRegistration> builtIns)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(builtIns);
        foreach (var builtIn in builtIns)
        {
            var protectedHosts = builtIn.Resources.SelectMany(r => r.AllowedHosts).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var overlaps = candidate.Resources.Any(r => r.AllowedHosts.Any(protectedHosts.Contains));
            if (!overlaps)
            {
                continue;
            }

            var genuine = candidate.ClientKind == builtIn.ClientKind
                && HostEquals(OAuthRegistrationInspector.GetAuthorizationHost(candidate), OAuthRegistrationInspector.GetAuthorizationHost(builtIn))
                && HostEquals(OAuthRegistrationInspector.GetTokenHost(candidate), OAuthRegistrationInspector.GetTokenHost(builtIn));
            if (!genuine)
            {
                return $"resources for hosts of the built-in '{builtIn.Id}' registration may only be obtained from its genuine authorization server";
            }
        }

        return null;
    }

    /// <summary>True for https://login.microsoftonline.com/&lt;single tenant segment&gt; (optionally with a trailing slash).</summary>
    public static bool IsMicrosoftAuthority(string? authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri)
        && IsSecureEndpoint(uri)
        && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.Query)
        && string.Equals(uri.Host, MicrosoftAuthorityHost, StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var tenant]
        && TenantPattern().IsMatch(tenant);

    public const string MicrosoftAuthorityHost = "login.microsoftonline.com";

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    private static bool HostEquals(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool IsSecureEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri
        && endpoint.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(endpoint.UserInfo)
        && string.IsNullOrEmpty(endpoint.Fragment)
        && !string.IsNullOrEmpty(endpoint.Host);

    public static bool IsLoopbackRedirect(Uri redirect)
    {
        if (!redirect.IsAbsoluteUri
            || redirect.Scheme != Uri.UriSchemeHttp
            || !string.IsNullOrEmpty(redirect.UserInfo)
            || !string.IsNullOrEmpty(redirect.Query)
            || !string.IsNullOrEmpty(redirect.Fragment))
        {
            return false;
        }

        // Uri normalizes "a/../b" away, so inspect the original text for traversal and require the root path.
        if (redirect.OriginalString.Contains("..", StringComparison.Ordinal) || redirect.AbsolutePath != "/")
        {
            return false;
        }

        return redirect.Host is "127.0.0.1" or "[::1]" or "localhost";
    }

    public static bool IsBrokerRedirect(Uri redirect, string? clientId) =>
        clientId is not null
        && redirect.IsAbsoluteUri
        && string.Equals(redirect.Scheme, BrokerScheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(redirect.Host, BrokerHost, StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(redirect.Query)
        && string.IsNullOrEmpty(redirect.Fragment)
        && string.Equals(redirect.AbsolutePath, "/" + clientId, StringComparison.OrdinalIgnoreCase);

    /// <summary>A lower-case DNS host name with at least two labels; no wildcards, IP literals or ports.</summary>
    public static bool IsValidHostName(string? host) =>
        host is not null
        && host.Length <= 253
        && !host.Any(char.IsAsciiLetterUpper)
        && host.Contains('.', StringComparison.Ordinal)
        && !host.Contains('*', StringComparison.Ordinal)
        && Uri.CheckHostName(host) == UriHostNameType.Dns
        && HostPattern().IsMatch(host);

    private static string? ValidateResources(IReadOnlyList<OAuthResource>? resources)
    {
        if (resources is null || resources.Count == 0)
        {
            return "at least one resource is required";
        }

        var resourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protocols = new HashSet<MailProtocol>();
        foreach (var resource in resources)
        {
            if (resource is null || !IsValidId(resource.Id))
            {
                return "a resource identifier is invalid";
            }

            if (!resourceIds.Add(resource.Id))
            {
                return "resource identifiers must be unique";
            }

            if (resource.Protocols is null || resource.Protocols.Count == 0)
            {
                return "a resource must name at least one protocol";
            }

            foreach (var protocol in resource.Protocols)
            {
                if (!Enum.IsDefined(protocol) || protocol == MailProtocol.Mock)
                {
                    return "a resource names an unsupported protocol";
                }

                if (!protocols.Add(protocol))
                {
                    return "a protocol is served by more than one resource";
                }
            }

            if (resource.AllowedHosts is null || resource.AllowedHosts.Count == 0)
            {
                return "a resource must list at least one allowed host";
            }

            if (!resource.AllowedHosts.All(IsValidHostName))
            {
                return "allowed hosts must be lower-case DNS names without wildcards or IP addresses";
            }

            if (resource.Scopes is null || !AreValidScopes(resource.Scopes.ReadOnly) || !AreValidScopes(resource.Scopes.Manage))
            {
                return "a resource must define non-empty read-only and manage scope sets";
            }
        }

        return null;
    }

    private static bool AreValidScopes(IReadOnlyList<string>? scopes) =>
        scopes is { Count: > 0 }
        && scopes.All(scope => !string.IsNullOrWhiteSpace(scope)
            && scope.Length <= MaxScopeLength
            && !scope.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)));

    private static string? ValidateEmailDomains(IReadOnlyList<string>? domains) =>
        domains is not null && !domains.All(IsValidHostName)
            ? "e-mail domains must be lower-case DNS names without wildcards"
            : null;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex ClientIdPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]{0,255}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex TenantPattern();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex HostPattern();
}
