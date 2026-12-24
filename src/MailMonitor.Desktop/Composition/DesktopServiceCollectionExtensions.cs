using MailMonitor.Application;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Configuration;
using MailMonitor.Application.Notifications;
using MailMonitor.Authentication;
using MailMonitor.Authentication.Google;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Infrastructure;
using MailMonitor.Infrastructure.AccountDiscovery;
using MailMonitor.Infrastructure.Import;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Infrastructure.Pictures;
using MailMonitor.Infrastructure.Updates;
using MailMonitor.Providers.MailKit;
using MailMonitor.Providers.Mock;
using MailMonitor.Security;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Composition;

internal static class DesktopServiceCollectionExtensions
{
    /// <summary>
    /// Registers every layer of the application plus the desktop platform services and view models.
    /// The shell-bound services (<see cref="IDialogService"/>, <see cref="IClipboardService"/>,
    /// <see cref="IWindowNavigator"/>) are registered by the caller because they depend on windows.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="paths">Resolved application paths.</param>
    /// <param name="configureMailKit">
    /// Optional IMAP/POP3 provider options (tests add the fake server's root as an additional trusted root). The same
    /// options are used by the background providers and by the connection test of the account wizard.
    /// </param>
    public static IServiceCollection AddMailMonitorDesktop(this IServiceCollection services, AppPaths paths, Action<MailKitProviderOptions>? configureMailKit = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<InAppNotificationService>();
        services.AddSingleton<IFullScreenDetector, FullScreenDetector>();
        services.AddSingleton<ISystemDoNotDisturb, SystemDoNotDisturb>();
        services.AddSingleton<NewMailPopupController>();
        services.AddSingleton<INotificationSoundPlayer, NotificationSoundPlayer>();
        services.AddSingleton<NewMailNotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<NewMailNotificationService>());
        services.AddSingleton<INotificationTester>(sp => sp.GetRequiredService<NewMailNotificationService>());
        services.AddSingleton(sp => WindowsAutoStartService.Create(paths.ProductName, sp.GetRequiredService<ILogger<WindowsAutoStartService>>()));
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

        // OAuth sign-in (Microsoft through MSAL/WAM, Google through the RFC 8252 loopback flow). The desktop supplies the
        // parent window for WAM and a browser launcher that opens only registered authorization endpoints; both are
        // registered before the authentication layers, which add defaults only when none exist. The Google callback page
        // texts are localized by the shell once the UI language is known (DesktopShell).
        services.AddSingleton<IParentWindowProvider, AvaloniaParentWindowProvider>();
        services.AddSingleton<IBrowserLauncher, OAuthBrowserLauncher>();
        services.AddMailMonitorAuthentication();
        services.AddGoogleAuthentication();
        services.AddSingleton<OAuthRegistrationStore>();
        services.AddSingleton<IOAuthSignInService, OAuthSignInService>();

        // PopMan / Thunderbird import. The import target shares the process-wide configuration write gate and the
        // application's account validator, and tells the account service about committed imports so monitoring and
        // the main window reload the accounts.
        services.AddSingleton(sp =>
        {
            var gate = sp.GetRequiredService<ConfigurationWriteGate>();
            var target = new ConfigurationImportTarget(
                sp.GetRequiredService<IConfigurationStore>(),
                AccountValidator.Validate,
                gate.WaitAsync,
                gate.Release);
            target.Committed += (_, _) => (sp.GetRequiredService<IAccountService>() as AccountService)?.NotifyAccountsChangedExternally();
            return target;
        });
        services.AddSingleton<IImportTarget>(sp => sp.GetRequiredService<ConfigurationImportTarget>());
        services.AddMailMonitorImport();

        // The mock provider stays registered: demo accounts (--demo, "Add demo accounts") use it.
        services.AddMockMailProvider();

        // Real IMAP/POP3 providers. The wizard's connection test builds its own short-lived factory from options
        // configured by the same delegate, so a test connection uses the transport policy of background monitoring.
        var mailKitOptions = new MailKitProviderOptions();
        configureMailKit?.Invoke(mailKitOptions);
        services.AddSingleton(mailKitOptions);
        services.AddMailKitProviders(configureMailKit);
        services.AddAccountDiscovery();
        services.AddRemotePictures();
        services.AddUpdateCheck(new UpdateCheckOptions(ProductInfo.ProjectUrl, ProductInfo.Version));
        services.AddSingleton<UpdateMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateMonitor>());

        services.AddSingleton<IConnectionTester, ConnectionTester>();
        services.AddSingleton<IAccountWizardLauncher, AccountWizardLauncher>();
        services.AddSingleton<IOAuthRegistrationsLauncher, OAuthRegistrationsLauncher>();
        services.AddSingleton<IImportLauncher, ImportLauncher>();
        services.AddTransient<OAuthRegistrationsViewModel>();
        // Created per wizard run and disposed by its window; ActivatorUtilities keeps the container from holding on to it.
        services.AddSingleton<Func<AccountWizardViewModel>>(sp => () => ActivatorUtilities.CreateInstance<AccountWizardViewModel>(sp));

        services.AddSingleton(sp => FormattedViewOptions.Detect(sp.GetRequiredService<AppPaths>().DataDirectory));
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<AccountsViewModel>();
        services.AddTransient<RulesViewModel>();
        services.AddSingleton<IPopManRulePasteLauncher, PopManRulePasteLauncher>();
        services.AddTransient<DiagnosticsViewModel>();
        services.AddTransient<AboutViewModel>();
        return services;
    }
}
