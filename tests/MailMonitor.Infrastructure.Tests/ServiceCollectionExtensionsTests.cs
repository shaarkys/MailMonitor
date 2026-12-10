using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.OAuth;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Infrastructure.Storage;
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
        }
    }
}
