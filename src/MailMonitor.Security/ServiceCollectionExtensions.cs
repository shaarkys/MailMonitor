using MailMonitor.Core.Security;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MailMonitor.Security;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the security services: <see cref="ISecretStore"/> as <see cref="OsSecretStore"/>,
    /// <see cref="LinkInspector"/> and <see cref="SafeMessageReader"/> (all singletons), plus
    /// <see cref="TimeProvider.System"/> unless a <see cref="TimeProvider"/> is already registered.
    /// </summary>
    public static IServiceCollection AddMailMonitorSecurity(this IServiceCollection services, SecretStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<OsSecretStore>();
        services.AddSingleton<ISecretStore>(provider => provider.GetRequiredService<OsSecretStore>());
        services.AddSingleton<LinkInspector>();
        services.AddSingleton<SafeMessageReader>();
        return services;
    }
}
