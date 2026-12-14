using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Infrastructure.Rules;
using MailMonitor.Infrastructure.Storage;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Infrastructure.Tests;

public sealed class ServiceCollectionExtensionsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Registers_singletons_bound_to_the_given_paths()
    {
        var paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));
        var services = new ServiceCollection().AddMailMonitorInfrastructure(paths);

        await using (var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }))
        {
            Assert.Same(paths, provider.GetRequiredService<AppPaths>());
            var store = Assert.IsType<JsonConfigurationStore>(provider.GetRequiredService<IConfigurationStore>());
            Assert.Same(store, provider.GetRequiredService<JsonConfigurationStore>());
            Assert.Equal(paths.ConfigFilePath, store.FilePath);
            var cache = Assert.IsType<SqliteMailboxCache>(provider.GetRequiredService<IMailboxCache>());
            Assert.Equal(paths.DatabasePath, cache.DatabasePath);
            var registry = provider.GetRequiredService<IOAuthProviderRegistry>();
            Assert.Same(provider.GetRequiredService<OAuthProviderRegistry>(), registry);
            Assert.NotNull(registry.Find("google"));

            await cache.InitializeAsync(TestContext.Current.CancellationToken);
            Assert.True(File.Exists(paths.DatabasePath));

            var ruleStore = provider.GetRequiredService<SqliteRuleStore>();
            Assert.Same(ruleStore, provider.GetRequiredService<IRuleAnnotationStore>());
            Assert.Same(ruleStore, provider.GetRequiredService<IRuleHistoryStore>());
            Assert.Same(ruleStore, provider.GetRequiredService<IRuleActionLedger>());
            Assert.IsType<JsonRuleTransferService>(provider.GetRequiredService<IRuleTransferService>());
            Assert.IsType<PopManRuleTextConverter>(provider.GetRequiredService<IRuleTextConverter>());
        }
    }

    [Fact]
    public async Task Body_text_extractor_resolves_once_security_services_are_present()
    {
        var paths = new AppPaths("Product", _temp.Path, false,
            _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));
        var services = new ServiceCollection().AddMailMonitorInfrastructure(paths);
        services.AddSingleton(sp => new SafeMessageReader(new LinkInspector(), sp.GetRequiredService<TimeProvider>()));

        await using var provider = services.BuildServiceProvider();
        Assert.IsType<SafeReaderBodyTextExtractor>(Assert.Single(provider.GetServices<IMessageBodyTextExtractor>()));
    }
}
