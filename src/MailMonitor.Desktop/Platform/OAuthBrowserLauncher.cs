using System.Net;
using System.Web;
using MailMonitor.Authentication.Google;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Platform;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Opens an OAuth authorization request in the system browser (RFC 8252: never an embedded web view) through the
/// platform <see cref="IExternalLauncher"/>, but only after checking that the request goes where the registry says:
/// the URL must be https, its scheme, host, port and path must equal the authorization endpoint of a configured
/// registration in the OAuth registry, its <c>client_id</c> must be that registration's client ID and its
/// <c>redirect_uri</c> must be a loopback address. Anything else is refused and logged without the URL.
/// </summary>
internal sealed partial class OAuthBrowserLauncher : IBrowserLauncher
{
    private readonly IOAuthProviderRegistry _registry;
    private readonly IExternalLauncher _launcher;
    private readonly ILogger<OAuthBrowserLauncher> _logger;

    public OAuthBrowserLauncher(IOAuthProviderRegistry registry, IExternalLauncher launcher, ILogger<OAuthBrowserLauncher> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _launcher = launcher;
        _logger = logger;
    }

    public async Task<bool> OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorizationUri);
        if (FindRegistration(authorizationUri, _registry.Registrations, out var reason) is not { } registration)
        {
            LogRefused(_logger, reason);
            return false;
        }

        var opened = await _launcher.OpenUrlAsync(authorizationUri, cancellationToken).ConfigureAwait(false);
        LogOpened(_logger, registration.Id, authorizationUri.IdnHost, opened);
        return opened;
    }

    /// <summary>
    /// Returns the configured registration whose authorization endpoint and client ID the request uses, or null with a
    /// log-safe <paramref name="reason"/>.
    /// </summary>
    internal static OAuthProviderRegistration? FindRegistration(Uri uri, IReadOnlyList<OAuthProviderRegistration> registrations, out string reason)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || uri.Fragment.Length > 0)
        {
            reason = "not an absolute https URL without user information and fragment";
            return null;
        }

        var endpointMatches = registrations
            .Where(r => r.IsConfigured && r.AuthorizationEndpoint is { } endpoint && SameEndpoint(endpoint, uri))
            .ToList();
        if (endpointMatches.Count == 0)
        {
            reason = "the host and path are not the authorization endpoint of a configured registration";
            return null;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var clientIds = query.GetValues("client_id");
        var redirects = query.GetValues("redirect_uri");
        if (clientIds is not [var clientId] || redirects is not [var redirect])
        {
            reason = "the request must carry exactly one client_id and one redirect_uri";
            return null;
        }

        if (!IsLoopbackRedirect(redirect))
        {
            reason = "the redirect URI is not a loopback address";
            return null;
        }

        var registration = endpointMatches.FirstOrDefault(r => string.Equals(r.ClientId, clientId, StringComparison.Ordinal));
        reason = registration is null ? "the client ID does not belong to the registration of this endpoint" : string.Empty;
        return registration;
    }

    private static bool SameEndpoint(Uri endpoint, Uri request) =>
        endpoint.Scheme == request.Scheme
        && string.Equals(endpoint.IdnHost, request.IdnHost, StringComparison.OrdinalIgnoreCase)
        && endpoint.Port == request.Port
        && string.Equals(endpoint.AbsolutePath, request.AbsolutePath, StringComparison.Ordinal);

    private static bool IsLoopbackRedirect(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var redirect)
        && redirect.Scheme == Uri.UriSchemeHttp
        && string.IsNullOrEmpty(redirect.UserInfo)
        && IPAddress.TryParse(redirect.Host.Trim('[', ']'), out var address)
        && IPAddress.IsLoopback(address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused to open an OAuth authorization request: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Opened the sign-in page of registration {RegistrationId} at {Host} in the system browser (started: {Opened})")]
    private static partial void LogOpened(ILogger logger, string registrationId, string host, bool opened);
}
