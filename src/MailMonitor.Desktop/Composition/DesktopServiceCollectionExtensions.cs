using MailMonitor.Application;
using MailMonitor.Application.Notifications;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Providers.Mock;
using MailMonitor.Security;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Desktop.Composition;

internal static class DesktopServiceCollectionExtensions
{
    /// <summary>
    /// Registers every layer of the application plus the desktop platform services and view models.
    /// The shell-bound services (<see cref="IDialogService"/>, <see cref="IClipboardService"/>,
    /// <see cref="IWindowNavigator"/>) are registered by the caller because they depend on windows.
    /// </summary>
    public static IServiceCollection AddMailMonitorDesktop(this IServiceCollection services, AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<InAppNotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<InAppNotificationService>());
        services.AddSingleton<IUserNotifier>(sp => sp.GetRequiredService<InAppNotificationService>());
        services.AddSingleton<IExternalLauncher, ExternalLauncher>();
        services.AddSingleton<IPlatformInfo, DesktopPlatformInfo>();
        services.AddSingleton<ConfigurationUpdater>();

        // Registered before the application layer, which only adds its English formatter if none exists.
        services.AddSingleton<INotificationTextFormatter, LocalizedNotificationTextFormatter>();

        services.AddMailMonitorSecurity(new SecretStoreOptions
        {
            ApplicationName = paths.ProductName,
            SecretsDirectory = paths.SecretsDirectory,
        });
        services.AddMailMonitorInfrastructure(paths);
        services.AddMailMonitorApplication();
        services.AddMockMailProvider();

        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<AccountsViewModel>();
        services.AddTransient<DiagnosticsViewModel>();
        return services;
    }
}
