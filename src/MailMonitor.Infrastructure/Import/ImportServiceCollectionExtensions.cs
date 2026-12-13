using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.Import.Thunderbird;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Import;

public static class ImportServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IImportService"/> with the PopMan and Thunderbird readers, the read-only file system and
    /// environment, and the import ledger (<c>import-ledger.json</c> in <see cref="AppPaths.ConfigDirectory"/>).
    /// Requires <see cref="AppPaths"/> and <see cref="IConfigurationStore"/> (see
    /// <see cref="ServiceCollectionExtensions.AddMailMonitorInfrastructure"/>); uses <see cref="IProviderPresetCatalog"/>
    /// and <see cref="IOAuthProviderRegistry"/> when registered.
    /// <para>
    /// <see cref="IImportTarget"/> is registered with <c>TryAdd</c> as a <see cref="ConfigurationImportTarget"/> without
    /// the shared configuration write gate. The desktop composition root should register its own
    /// <see cref="ConfigurationImportTarget"/> (with <c>ConfigurationWriteGate</c> and <c>AccountValidator</c>) before
    /// calling this method, or replace the registration.
    /// </para>
    /// </summary>
    public static IServiceCollection AddMailMonitorImport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IImportFileSystem, PhysicalImportFileSystem>();
        services.TryAddSingleton<IImportEnvironment, SystemImportEnvironment>();
        services.TryAddSingleton<IPopManRegistry>(_ => OperatingSystem.IsWindows() ? new WindowsPopManRegistry() : new UnavailablePopManRegistry());
        services.TryAddSingleton(sp => new ImportAccountBuilder(sp.GetService<IProviderPresetCatalog>(), sp.GetService<IOAuthProviderRegistry>()));
        services.TryAddSingleton<IImportLedger>(sp => new JsonImportLedger(
            Path.Combine(sp.GetRequiredService<AppPaths>().ConfigDirectory, JsonImportLedger.FileName),
            sp.GetRequiredService<ILogger<JsonImportLedger>>()));
        services.TryAddSingleton<IImportTarget>(sp => new ConfigurationImportTarget(sp.GetRequiredService<IConfigurationStore>()));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IImportSource, PopManImportSource>(sp => new PopManImportSource(
            sp.GetRequiredService<IImportFileSystem>(),
            sp.GetRequiredService<IImportEnvironment>(),
            sp.GetRequiredService<IPopManRegistry>(),
            sp.GetRequiredService<ImportAccountBuilder>(),
            sp.GetRequiredService<ILogger<PopManImportSource>>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IImportSource, ThunderbirdImportSource>(sp => new ThunderbirdImportSource(
            sp.GetRequiredService<IImportFileSystem>(),
            sp.GetRequiredService<IImportEnvironment>(),
            sp.GetRequiredService<ImportAccountBuilder>(),
            sp.GetRequiredService<ILogger<ThunderbirdImportSource>>())));

        services.TryAddSingleton<IImportService>(sp => new ImportService(
            sp.GetServices<IImportSource>(),
            sp.GetRequiredService<IImportTarget>(),
            sp.GetRequiredService<IImportLedger>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ImportService>>()));
        return services;
    }
}
