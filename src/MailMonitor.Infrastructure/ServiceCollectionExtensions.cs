using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="AppPaths"/>, the JSON configuration store, the SQLite message cache and the
    /// OAuth provider registry as singletons. The registry starts with the built-in and file layers;
    /// call <see cref="OAuthProviderRegistry.Reload"/> once the configuration is loaded (and after each
    /// saved change) to include advanced-mode registrations.
    /// </summary>
    public static IServiceCollection AddMailMonitorInfrastructure(this IServiceCollection services, AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(paths);

        services.AddSingleton(sp => new JsonConfigurationStore(
            paths.ConfigFilePath,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<JsonConfigurationStore>>()));
        services.AddSingleton<IConfigurationStore>(sp => sp.GetRequiredService<JsonConfigurationStore>());

        services.AddSingleton(sp => new SqliteMailboxCache(
            paths.DatabasePath,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SqliteMailboxCache>>()));
        services.AddSingleton<IMailboxCache>(sp => sp.GetRequiredService<SqliteMailboxCache>());

        services.AddSingleton(sp => new OAuthRegistryLoader(paths, sp.GetRequiredService<ILogger<OAuthRegistryLoader>>()));
        services.AddSingleton(sp => new OAuthProviderRegistry(sp.GetRequiredService<OAuthRegistryLoader>()));
        services.AddSingleton<IOAuthProviderRegistry>(sp => sp.GetRequiredService<OAuthProviderRegistry>());

        return services;
    }
}
