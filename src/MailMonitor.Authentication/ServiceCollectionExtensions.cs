using MailMonitor.Authentication.Microsoft;
using MailMonitor.Core.Authentication;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Authentication;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers OAuth sign-in:
    /// <list type="bullet">
    /// <item><see cref="OAuthTokenService"/> as the application's <see cref="IAccessTokenProvider"/> (singleton);</item>
    /// <item><see cref="MicrosoftOAuthClient"/> as an <see cref="IOAuthProviderClient"/> (other providers, e.g. Google,
    /// add their own <see cref="IOAuthProviderClient"/> registrations with <c>AddSingleton&lt;IOAuthProviderClient, ...&gt;</c>);</item>
    /// <item><see cref="MsalClientFactory"/> and <see cref="MsalTokenCachePersistence"/> (OS-protected MSAL cache);</item>
    /// <item><see cref="NullParentWindowProvider"/> as <see cref="IParentWindowProvider"/> unless one is registered (the
    /// desktop layer registers its own, before or after this call, to supply the window handle WAM needs).</item>
    /// </list>
    /// Requires <see cref="IOAuthProviderRegistry"/> (infrastructure) and logging. The token cache directory defaults to
    /// <see cref="SecretStoreOptions.SecretsDirectory"/> (registered by <c>AddMailMonitorSecurity</c>) unless
    /// <paramref name="configure"/> sets <see cref="MicrosoftAuthenticationOptions.CacheDirectory"/>.
    /// </summary>
    public static IServiceCollection AddMailMonitorAuthentication(
        this IServiceCollection services,
        Action<MicrosoftAuthenticationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IParentWindowProvider>(NullParentWindowProvider.Instance);

        services.TryAddSingleton(sp =>
        {
            var options = new MicrosoftAuthenticationOptions();
            if (sp.GetService<SecretStoreOptions>() is { } secretOptions)
            {
                options.CacheDirectory = secretOptions.SecretsDirectory;
                options.ApplicationName = secretOptions.ApplicationName;
                options.ApplicationId = secretOptions.ApplicationId;
            }

            configure?.Invoke(options);
            options.Validate();
            return options;
        });

        services.TryAddSingleton<MsalTokenCachePersistence>();
        services.TryAddSingleton<IMsalTokenCachePersistence>(sp => sp.GetRequiredService<MsalTokenCachePersistence>());
        services.TryAddSingleton(sp => new MsalClientFactory(
            sp.GetRequiredService<MicrosoftAuthenticationOptions>(),
            sp.GetRequiredService<IMsalTokenCachePersistence>(),
            new DeferredParentWindowProvider(sp),
            sp.GetRequiredService<ILogger<MsalClientFactory>>()));
        services.TryAddSingleton<IMsalClientFactory>(sp => sp.GetRequiredService<MsalClientFactory>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOAuthProviderClient, MicrosoftOAuthClient>());

        services.TryAddSingleton<OAuthTokenService>();
        services.TryAddSingleton<IAccessTokenProvider>(sp => sp.GetRequiredService<OAuthTokenService>());
        return services;
    }

    /// <summary>
    /// Resolves <see cref="IParentWindowProvider"/> on every call, so a provider registered later by the desktop layer
    /// (or replaced after the main window exists) is honoured without rebuilding the MSAL clients.
    /// </summary>
    private sealed class DeferredParentWindowProvider(IServiceProvider services) : IParentWindowProvider
    {
        public nint GetParentWindowHandle() => services.GetRequiredService<IParentWindowProvider>().GetParentWindowHandle();
    }
}
