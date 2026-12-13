using MailMonitor.Core.Authentication;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Providers.MailKit;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="MailKitProviderFactory"/> (IMAP and POP3) as an additional <see cref="IMailProviderFactory"/>.
    /// Uses the registered <see cref="ISecretStore"/>, <see cref="TimeProvider"/> (adds <see cref="TimeProvider.System"/>
    /// if none) and <see cref="ILoggerFactory"/>, and, when registered, <see cref="IAccessTokenProvider"/> and
    /// <see cref="IOAuthProviderRegistry"/> for OAuth accounts. The options are validated when the factory is created.
    /// </summary>
    public static IServiceCollection AddMailKitProviders(this IServiceCollection services, Action<MailKitProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new MailKitProviderOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMailProviderFactory, MailKitProviderFactory>(sp => new MailKitProviderFactory(
            options,
            sp.GetService<ISecretStore>(),
            sp.GetService<IAccessTokenProvider>(),
            sp.GetService<IOAuthProviderRegistry>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILoggerFactory>())));
        return services;
    }
}
