using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Infrastructure.Rules;
using MailMonitor.Infrastructure.Storage;
using MailMonitor.Security.Content;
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
    /// Rule support: <see cref="SqliteRuleStore"/> (annotations, history, executed-action ledger in the cache database),
    /// <see cref="IRuleTransferService"/> (JSON export/import), <see cref="IRuleTextConverter"/> (PopMan rule text) and
    /// <see cref="IMessageBodyTextExtractor"/>, which needs the security services' <see cref="SafeMessageReader"/>.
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

        services.AddSingleton(sp => new SqliteRuleStore(
            sp.GetRequiredService<SqliteMailboxCache>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SqliteRuleStore>>()));
        services.AddSingleton<IRuleAnnotationStore>(sp => sp.GetRequiredService<SqliteRuleStore>());
        services.AddSingleton<IRuleHistoryStore>(sp => sp.GetRequiredService<SqliteRuleStore>());
        services.AddSingleton<IRuleActionLedger>(sp => sp.GetRequiredService<SqliteRuleStore>());
        services.TryAddSingleton<IRuleTransferService>(sp => new JsonRuleTransferService(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IRuleTextConverter, PopManRuleTextConverter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessageBodyTextExtractor, SafeReaderBodyTextExtractor>(
            sp => new SafeReaderBodyTextExtractor(sp.GetRequiredService<SafeMessageReader>())));

        services.AddSingleton(sp => new OAuthRegistryLoader(paths, sp.GetRequiredService<ILogger<OAuthRegistryLoader>>()));
        services.AddSingleton(sp => new OAuthProviderRegistry(sp.GetRequiredService<OAuthRegistryLoader>()));
        services.AddSingleton<IOAuthProviderRegistry>(sp => sp.GetRequiredService<OAuthProviderRegistry>());

        return services;
    }
}
