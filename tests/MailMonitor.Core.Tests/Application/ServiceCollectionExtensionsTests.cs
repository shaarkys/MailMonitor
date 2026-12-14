using Xunit;
using MailMonitor.Application;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Notifications;
using MailMonitor.Application.Rules;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Core.Tests.Application.Fakes;
using MailMonitor.Providers.Mock;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Core.Tests.Application;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public async Task AddMailMonitorApplication_RegistersAllServices_WithOneSyncCoordinatorInstance()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IConfigurationStore>(new InMemoryConfigurationStore());
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        var cache = new InMemoryMailboxCache();
        var ruleStore = new InMemoryRuleStore(cache);
        services.AddSingleton<IMailboxCache>(cache);
        services.AddSingleton<IRuleAnnotationStore>(ruleStore);
        services.AddSingleton<IRuleHistoryStore>(ruleStore);
        services.AddSingleton<IRuleActionLedger>(ruleStore);
        services.AddMailMonitorApplication();
        services.AddMockMailProvider();
        services.AddMockMailProvider();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var coordinator = provider.GetRequiredService<ISyncCoordinator>();
        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.IsType<SyncCoordinator>(coordinator);
        Assert.Contains(hosted, h => ReferenceEquals(h, coordinator));
        Assert.Contains(hosted, h => h is NotificationCoordinator);
        var rules = Assert.Single(hosted.OfType<RuleProcessingService>());
        Assert.Same(rules, provider.GetRequiredService<IRuleProcessingService>());
        Assert.Same(coordinator, provider.GetRequiredService<ISyncCycleProcessorRegistry>());
        Assert.IsType<RuleEvaluator>(provider.GetRequiredService<IRuleEvaluator>());

        // Rules attach to the sync coordinator before it starts its first cycle.
        Assert.True(
            hosted.FindIndex(h => h is RuleProcessingService) < hosted.FindIndex(h => ReferenceEquals(h, coordinator)),
            "Rule processing must be registered before the sync coordinator.");

        // Notifications start before and stop after synchronization (hosts stop in reverse order).
        Assert.True(
            hosted.FindIndex(h => h is NotificationCoordinator) < hosted.FindIndex(h => ReferenceEquals(h, coordinator)),
            "The notification coordinator must be registered before the sync coordinator.");
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        Assert.NotNull(provider.GetRequiredService<IAccountService>());
        Assert.NotNull(provider.GetRequiredService<IMessageOperationService>());
        Assert.NotNull(provider.GetRequiredService<IMailProviderRegistry>());
        Assert.IsType<DefaultNotificationTextFormatter>(provider.GetRequiredService<INotificationTextFormatter>());
        Assert.IsType<MockMailProviderFactory>(Assert.Single(provider.GetServices<IMailProviderFactory>()));
    }

    [Fact]
    public void CustomRegistrations_AreNotReplaced()
    {
        var formatter = new DefaultNotificationTextFormatter();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<INotificationTextFormatter>(formatter);
        services.AddSingleton<TimeProvider>(time);

        services.AddMailMonitorApplication();

        using var provider = services.BuildServiceProvider();
        Assert.Same(formatter, provider.GetRequiredService<INotificationTextFormatter>());
        Assert.Same(time, provider.GetRequiredService<TimeProvider>());
    }
}
