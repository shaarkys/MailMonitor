using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Composition;
using MailMonitor.Desktop.Services;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Providers.MailKit;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// The real composition (mock provider, SQLite cache and JSON configuration in a temporary directory,
/// volatile secret store) for headless window tests. Optionally seeded with the three demo accounts
/// and synchronized once.
/// </summary>
internal sealed class DemoEnvironment : IAsyncDisposable
{
    private readonly DirectoryInfo _root;
    private readonly List<IHostedService> _hostedServices;

    private DemoEnvironment(DirectoryInfo root, ServiceProvider services)
    {
        _root = root;
        Services = services;
        _hostedServices = services.GetServices<IHostedService>().ToList();
    }

    public ServiceProvider Services { get; }

    public IDialogService Dialogs => Services.GetRequiredService<IDialogService>();

    /// <param name="seedDemoAccounts">Seed the three demo accounts and synchronize once.</param>
    /// <param name="cancellationToken">Test cancellation.</param>
    /// <param name="configureMailKit">MailKit provider options.</param>
    /// <param name="seedDemoRules">Also store the demo example rules (as <c>--demo</c> does) before the first synchronization.</param>
    /// <param name="configureServices">Last-registration overrides (e.g. a recording notification service).</param>
    /// <param name="beforeStart">Runs after seeding and before the hosted services start (e.g. configuration changes).</param>
    public static async Task<DemoEnvironment> CreateAsync(
        bool seedDemoAccounts,
        CancellationToken cancellationToken,
        Action<MailKitProviderOptions>? configureMailKit = null,
        bool seedDemoRules = false,
        Action<IServiceCollection>? configureServices = null,
        Func<IServiceProvider, Task>? beforeStart = null)
    {
        var root = Directory.CreateTempSubdirectory("mm-headless-");
        string Dir(string name) => Path.Combine(root.FullName, name);
        var paths = new AppPaths("MailMonitorTest", root.FullName, isPortable: true, Dir("Config"), Dir("Storage"), Dir("Logs"), Dir("Secrets"));
        paths.EnsureCreated();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddMailMonitorDesktop(paths, configureMailKit);
        collection.AddSingleton<ISecretStore>(new InMemorySecretStore());
        collection.AddSingleton(Substitute.For<IDialogService>());
        collection.AddSingleton(Substitute.For<IClipboardService>());
        collection.AddSingleton(Substitute.For<IWindowNavigator>());
        configureServices?.Invoke(collection);

        var environment = new DemoEnvironment(root, collection.BuildServiceProvider());
        await environment.Services.GetRequiredService<IMailboxCache>().InitializeAsync(cancellationToken);
        if (seedDemoAccounts)
        {
            await DemoAccountSeeder.SeedIfEmptyAsync(environment.Services.GetRequiredService<IAccountService>(), cancellationToken);
        }

        if (seedDemoRules)
        {
            await environment.Services.GetRequiredService<ConfigurationUpdater>().UpdateRulesAsync(_ => DemoRules.Create(), cancellationToken);
        }

        if (beforeStart is not null)
        {
            await beforeStart(environment.Services);
        }

        foreach (var service in environment._hostedServices)
        {
            await service.StartAsync(cancellationToken);
        }

        if (seedDemoAccounts)
        {
            await environment.Services.GetRequiredService<ISyncCoordinator>().RefreshAsync(null, cancellationToken);
        }

        return environment;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in _hostedServices)
        {
            await service.StopAsync(CancellationToken.None);
        }

        await Services.DisposeAsync();
        try
        {
            _root.Delete(recursive: true);
        }
        catch (IOException)
        {
            // SQLite may release its file a moment later; a leftover temp directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }
}
