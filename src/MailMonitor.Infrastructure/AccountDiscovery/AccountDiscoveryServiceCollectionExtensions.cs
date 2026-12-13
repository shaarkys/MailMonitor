using System.Net;
using System.Net.Http.Headers;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.AccountDiscovery;

public static class AccountDiscoveryServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IAccountDiscoveryService"/>, <see cref="IProviderPresetCatalog"/> (embedded
    /// presets), <see cref="IMxResolver"/> (DnsClient, system name servers) and the named HTTP client
    /// <see cref="AccountDiscoveryService.HttpClientName"/>. Requires an <see cref="IOAuthProviderRegistry"/>
    /// registration (added by <see cref="ServiceCollectionExtensions.AddMailMonitorInfrastructure"/>).
    /// The HTTP client does not follow redirects itself, sends only the product name as User-Agent,
    /// uses no cookies, no automatic decompression and the default certificate validation, and has the
    /// factory's request logging removed so that request URIs (which may carry the opt-in
    /// <c>emailaddress</c> parameter) are never logged.
    /// </summary>
    public static IServiceCollection AddAccountDiscovery(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IProviderPresetCatalog>(sp => new ProviderPresetCatalog(sp.GetRequiredService<ILogger<ProviderPresetCatalog>>()));
        services.TryAddSingleton<IMxResolver, DnsClientMxResolver>();
        services.TryAddSingleton<IAccountDiscoveryService, AccountDiscoveryService>();

        services.AddHttpClient(AccountDiscoveryService.HttpClientName, (sp, client) =>
            {
                // Safety net above the per-request timeout enforced by the fetcher.
                client.Timeout = DiscoveryHttpFetcher.RequestTimeout + TimeSpan.FromSeconds(5);
                client.DefaultRequestVersion = HttpVersion.Version11;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                var productName = sp.GetService<AppPaths>()?.ProductName ?? AppPaths.DefaultProductName;
                if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd(productName))
                {
                    client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppPaths.DefaultProductName, null));
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = DiscoveryHttpFetcher.RequestTimeout,
                MaxResponseHeadersLength = 64,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            .RemoveAllLoggers();

        return services;
    }
}
