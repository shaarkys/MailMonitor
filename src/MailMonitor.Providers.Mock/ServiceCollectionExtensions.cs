using MailMonitor.Core.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MailMonitor.Providers.Mock;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the mock provider factory as an additional <see cref="IMailProviderFactory"/>.
    /// Uses the registered <see cref="TimeProvider"/> (adds <see cref="TimeProvider.System"/> if none).
    /// </summary>
    public static IServiceCollection AddMockMailProvider(this IServiceCollection services) =>
        AddMockMailProvider(services, new MockProviderOptions());

    public static IServiceCollection AddMockMailProvider(this IServiceCollection services, MockProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMailProviderFactory, MockMailProviderFactory>(
            sp => new MockMailProviderFactory(sp.GetRequiredService<TimeProvider>(), options)));
        return services;
    }
}
