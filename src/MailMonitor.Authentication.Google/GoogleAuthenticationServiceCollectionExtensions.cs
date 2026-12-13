using System.Net;
using System.Security.Authentication;
using MailMonitor.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Authentication.Google;

public static class GoogleAuthenticationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Google installed-app client as an <see cref="IOAuthProviderClient"/> (picked up by
    /// <see cref="OAuthTokenService"/>), plus <see cref="GoogleOAuthClient"/>, <see cref="GoogleRefreshTokenStore"/>,
    /// <see cref="GoogleBroadScopeConsent"/> and a default <see cref="IBrowserLauncher"/> that uses the platform
    /// <c>IExternalLauncher</c>. Requires an <see cref="ISecretStore"/> registration. The named HTTP client never follows
    /// redirects, uses no cookies, requires TLS 1.2+ with default certificate validation and has request logging removed
    /// so token-endpoint URLs and bodies never reach the logs.
    /// </summary>
    public static IServiceCollection AddGoogleAuthentication(this IServiceCollection services, Action<GoogleOAuthOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new GoogleOAuthOptions();
        configure?.Invoke(options);
        options.Validate();

        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);
        services.TryAddSingleton(sp => new GoogleRefreshTokenStore(sp.GetRequiredService<ISecretStore>()));
        services.TryAddSingleton(sp => new GoogleBroadScopeConsent(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IBrowserLauncher, ExternalLauncherBrowserLauncher>();
        services.TryAddSingleton(sp => new GoogleOAuthClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<GoogleRefreshTokenStore>(),
            sp.GetRequiredService<IBrowserLauncher>(),
            sp.GetRequiredService<GoogleBroadScopeConsent>(),
            sp.GetRequiredService<GoogleOAuthOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<GoogleOAuthClient>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOAuthProviderClient, GoogleOAuthClient>(sp => sp.GetRequiredService<GoogleOAuthClient>()));

        services.AddHttpClient(GoogleOAuthConstants.HttpClientName, client =>
            {
                // Safety net above the per-request timeout enforced by the token client.
                client.Timeout = options.HttpTimeout + TimeSpan.FromSeconds(5);
                client.DefaultRequestVersion = HttpVersion.Version11;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = options.HttpTimeout,
                MaxResponseHeadersLength = 64,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
            })
            .RemoveAllLoggers();

        return services;
    }
}
