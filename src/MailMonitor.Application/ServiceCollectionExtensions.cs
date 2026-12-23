using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Configuration;
using MailMonitor.Application.Notifications;
using MailMonitor.Application.Operations;
using MailMonitor.Application.Providers;
using MailMonitor.Application.Rules;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Rules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MailMonitor.Application;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the application services. Requires logging and implementations of the Core
    /// contracts (<c>IConfigurationStore</c>, <c>ISecretStore</c>, <c>IMailboxCache</c>, at least one
    /// <c>IMailProviderFactory</c>); <c>INotificationService</c> and <c>IAccessTokenProvider</c> are optional.
    /// Register a localized <see cref="INotificationTextFormatter"/> to replace the English default.
    /// Rule processing additionally requires <see cref="IRuleAnnotationStore"/>, <see cref="IRuleHistoryStore"/> and
    /// <see cref="IRuleActionLedger"/> (the infrastructure registers SQLite implementations); an
    /// <see cref="IMessageBodyTextExtractor"/> is optional (without it body conditions never match).
    /// </summary>
    public static IServiceCollection AddMailMonitorApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ConfigurationWriteGate>();
        services.TryAddSingleton<AccountSyncGate>();
        services.TryAddSingleton<IMailProviderRegistry, MailProviderRegistry>();
        services.TryAddSingleton<IAccountService, AccountService>();
        services.TryAddSingleton<IMessageOperationService, MessageOperationService>();
        services.TryAddSingleton<INotificationTextFormatter, DefaultNotificationTextFormatter>();

        // One instance serves as hosted service and as ISyncCoordinator.
        services.TryAddSingleton<SyncCoordinator>();
        services.TryAddSingleton<ISyncCoordinator>(sp => sp.GetRequiredService<SyncCoordinator>());
        services.TryAddSingleton<ISyncCycleProcessorRegistry>(sp => sp.GetRequiredService<SyncCoordinator>());

        services.TryAddSingleton<IRuleEvaluator>(_ => new RuleEvaluator());
        services.TryAddSingleton<RuleProcessingService>();
        services.TryAddSingleton<IRuleProcessingService>(sp => sp.GetRequiredService<RuleProcessingService>());

        // Hosted services start in registration order and stop in reverse order. The notification
        // coordinator is registered first so it is subscribed before the first cycle runs and stays
        // subscribed until the sync coordinator has stopped (cycles finishing during shutdown are announced).
        // Rule processing attaches to the sync coordinator first, so the first cycle already runs the rules.
        services.AddHostedService(sp => sp.GetRequiredService<RuleProcessingService>());
        services.TryAddSingleton<NotificationCoordinator>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<SyncCoordinator>());

        return services;
    }
}
