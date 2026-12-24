using System.Net;
using System.Net.Http.Headers;
using MailMonitor.Core.Updates;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MailMonitor.Infrastructure.Updates;

public static class UpdateServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IUpdateChecker"/> for the project's GitHub releases. The HTTP client sends only the product
    /// name as User-Agent (GitHub requires one), keeps no cookies, does not follow redirects itself, uses the default
    /// certificate validation and has the factory's request logging removed.
    /// </summary>
    public static IServiceCollection AddUpdateCheck(this IServiceCollection services, UpdateCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<IUpdateChecker, GitHubUpdateChecker>();
        services.AddHttpClient(GitHubUpdateChecker.HttpClientName, (sp, client) =>
            {
                client.Timeout = GitHubUpdateChecker.RequestTimeout + TimeSpan.FromSeconds(5);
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
                ConnectTimeout = GitHubUpdateChecker.RequestTimeout,
                MaxResponseHeadersLength = 64,
            })
            .RemoveAllLoggers();
        return services;
    }
}
