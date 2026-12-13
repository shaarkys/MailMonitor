using System.Text.RegularExpressions;
using MailMonitor.Core.Authentication;

namespace MailMonitor.Authentication.Microsoft;

/// <summary>Identifies one MSAL public client application: client ID plus resolved authority.</summary>
/// <param name="ClientId">Public client ID of the registration (not a secret).</param>
/// <param name="Authority">Absolute authority URI, e.g. https://login.microsoftonline.com/common/.</param>
public sealed record MsalClientKey(string ClientId, Uri Authority);

/// <summary>
/// Resolves the MSAL authority of a registration. Only the Microsoft Entra global cloud
/// (<c>login.microsoftonline.com</c>) is accepted: the built-in resources' token audience
/// (<c>outlook.office.com</c> for <c>outlook.office365.com</c>) belongs to that cloud. The tenant segment comes from
/// <see cref="OAuthProviderRegistration.Tenant"/> when set, otherwise from the authority path; "common" is narrowed to
/// "consumers" or "organizations" when the registration accepts only personal or only work/school accounts.
/// </summary>
public static partial class MicrosoftAuthority
{
    /// <summary>Host of the Microsoft Entra global-cloud authority.</summary>
    public const string GlobalAuthorityHost = "login.microsoftonline.com";

    /// <summary>Home tenant of personal Microsoft accounts (microsoft.md §2.2).</summary>
    public const string ConsumersTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>Builds the client key or throws <see cref="TokenAcquisitionException"/> (<see cref="TokenFailureKind.NotConfigured"/>).</summary>
    public static MsalClientKey CreateKey(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (string.IsNullOrWhiteSpace(registration.ClientId))
        {
            throw new TokenAcquisitionException(TokenFailureKind.NotConfigured, OAuthTokenService.NotConfiguredMessage(registration.DisplayName));
        }

        return new MsalClientKey(registration.ClientId, Resolve(registration));
    }

    /// <summary>Returns the effective authority URI (always ending with "/").</summary>
    public static Uri Resolve(OAuthProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (!Uri.TryCreate(registration.Authority, UriKind.Absolute, out var authority)
            || authority.Scheme != Uri.UriSchemeHttps
            || !string.Equals(authority.Host, GlobalAuthorityHost, StringComparison.OrdinalIgnoreCase)
            || !authority.IsDefaultPort
            || !string.IsNullOrEmpty(authority.UserInfo)
            || !string.IsNullOrEmpty(authority.Query)
            || !string.IsNullOrEmpty(authority.Fragment))
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                $"The {registration.DisplayName} registration must use the authority https://{GlobalAuthorityHost}/<tenant>.");
        }

        var segments = authority.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var tenant = !string.IsNullOrWhiteSpace(registration.Tenant) ? registration.Tenant.Trim()
            : segments.Length == 1 ? segments[0]
            : null;
        if (tenant is null || segments.Length > 1 || !TenantPattern().IsMatch(tenant))
        {
            throw new TokenAcquisitionException(
                TokenFailureKind.NotConfigured,
                $"The {registration.DisplayName} registration has no valid tenant (common, organizations, consumers, a tenant ID or a verified domain).");
        }

        if (string.Equals(tenant, "common", StringComparison.OrdinalIgnoreCase))
        {
            tenant = registration.AccountTypes switch
            {
                OAuthAccountTypes.Personal => "consumers",
                OAuthAccountTypes.WorkOrSchool => "organizations",
                _ => "common",
            };
        }

        return new Uri($"https://{GlobalAuthorityHost}/{tenant.ToLowerInvariant()}/", UriKind.Absolute);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]{0,255}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex TenantPattern();
}
