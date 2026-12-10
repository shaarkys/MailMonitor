using MailMonitor.Core.Security;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Security.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    private static readonly SecretStoreOptions Options = new()
    {
        SecretsDirectory = Path.Combine(Path.GetTempPath(), "mm-di-" + Guid.NewGuid().ToString("N")),
    };

    [Fact]
    public void RegistersSingletons()
    {
        using var provider = new ServiceCollection().AddMailMonitorSecurity(Options).BuildServiceProvider();

        var store = provider.GetRequiredService<ISecretStore>();
        Assert.IsType<OsSecretStore>(store);
        Assert.Same(store, provider.GetRequiredService<ISecretStore>());
        Assert.Same(store, provider.GetRequiredService<OsSecretStore>());
        Assert.Same(provider.GetRequiredService<LinkInspector>(), provider.GetRequiredService<LinkInspector>());
        Assert.Same(provider.GetRequiredService<SafeMessageReader>(), provider.GetRequiredService<SafeMessageReader>());
        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public void KeepsExistingTimeProvider()
    {
        var fake = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(fake);
        using var provider = services.AddMailMonitorSecurity(Options).BuildServiceProvider();
        Assert.Same(fake, provider.GetRequiredService<TimeProvider>());
    }

    [Fact]
    public void InvalidOptions_FailAtRegistration()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddMailMonitorSecurity(new SecretStoreOptions { SecretsDirectory = "relative" }));
    }
}
