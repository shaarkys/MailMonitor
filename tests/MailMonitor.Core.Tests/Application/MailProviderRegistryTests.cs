using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Providers;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Core.Tests.Application;

public sealed class MailProviderRegistryTests
{
    [Fact]
    public async Task AcquireProvider_CachesOneInstancePerAccount()
    {
        var factory = MockFactory();
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var a = TestAccounts.Mock();
        var b = TestAccounts.Mock();

        var first = Use(registry, a);
        var again = Use(registry, a with { DisplayName = "Renamed" });
        var other = Use(registry, b);

        Assert.Same(first, again);
        Assert.NotSame(first, other);
        factory.Received(2).Create(Arg.Any<AccountSettings>());
    }

    [Fact]
    public async Task AcquireProvider_WithDifferentConnectionSettings_ReplacesTheOutdatedInstance()
    {
        var factory = MockFactory();
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        var original = (FakeMailProvider)Use(registry, account);

        var changed = account with { PresetId = "other-server", PollInterval = TimeSpan.FromMinutes(9) };
        var replacement = Use(registry, changed);

        Assert.NotSame(original, replacement);
        Assert.Same(replacement, Use(registry, changed with { DisplayName = "Cosmetic change" }));
        factory.Received(1).Create(Arg.Is<AccountSettings>(a => a.PresetId == "other-server"));
        await TestWait.UntilAsync(() => original.Disposed, "outdated provider disposed");
    }

    /// <summary>
    /// Every load of the settings creates new list objects, and records compare lists by reference. A list that is not
    /// neutralized would replace the connection (and forget the server's capabilities) on nearly every use.
    /// </summary>
    [Fact]
    public async Task AcquireProvider_WithSettingsLoadedAgain_KeepsTheInstance()
    {
        var factory = MockFactory();
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        var first = Use(registry, account);

        var lists = typeof(AccountSettings).GetProperties()
            .Where(p => p.PropertyType != typeof(string) && p.PropertyType.IsAssignableTo(typeof(System.Collections.IEnumerable)))
            .ToList();
        Assert.Contains(lists, p => p.Name == nameof(AccountSettings.ExcludedFolders));
        foreach (var property in lists)
        {
            var loadedAgain = account with { };
            var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(property.PropertyType.GetGenericArguments()[0]));
            property.SetValue(loadedAgain, list);
            Assert.True(ReferenceEquals(first, Use(registry, loadedAgain)), $"{property.Name} replaced the provider");
        }

        // Choices about folders and the view do not change the connection either.
        Assert.Same(first, Use(registry, account with
        {
            MonitorAllFolders = true,
            AllFolders = new AllFoldersMonitoringOptions { IncludeJunk = true },
            ExcludedFolders = ["Trash"],
            View = new AccountViewSettings { GroupByFolder = true },
        }));
        factory.Received(1).Create(Arg.Any<AccountSettings>());
    }

    [Fact]
    public async Task AcquireProvider_IsThreadSafe()
    {
        var factory = MockFactory();
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();

        var providers = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => Use(registry, account))));

        Assert.Single(providers.Distinct());
        factory.Received(1).Create(Arg.Any<AccountSettings>());
    }

    [Fact]
    public async Task AcquireProvider_UsesFactorySupportingTheProtocol()
    {
        var imap = Substitute.For<IMailProviderFactory>();
        imap.Supports(MailProtocol.Imap).Returns(true);
        var mock = MockFactory();
        await using var registry = new MailProviderRegistry([imap, mock], NullLogger<MailProviderRegistry>.Instance);

        Use(registry, TestAccounts.Mock());

        imap.DidNotReceive().Create(Arg.Any<AccountSettings>());
        mock.Received(1).Create(Arg.Any<AccountSettings>());
    }

    [Fact]
    public async Task AcquireProvider_WithoutFactory_ThrowsConfigurationError()
    {
        await using var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);

        var ex = Assert.Throws<MailProviderException>(() => registry.AcquireProvider(TestAccounts.Imap()));

        Assert.Equal(ProviderErrorCategory.Configuration, ex.Category);
    }

    [Fact]
    public async Task Release_DisposesAndForgetsTheProvider()
    {
        var factory = MockFactory();
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        var first = (FakeMailProvider)Use(registry, account);

        await registry.ReleaseAsync(account.Id);
        var second = Use(registry, account);

        Assert.True(first.Disposed);
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task Release_UnknownAccount_IsNoOp()
    {
        await using var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);

        await registry.ReleaseAsync(AccountId.New());
    }

    [Fact]
    public async Task Release_WhenDisposeThrows_StillForgetsTheProvider()
    {
        var failing = Substitute.For<IMailProvider>();
        // NSubstitute configures the return value by calling the member; the ValueTask is not consumed.
#pragma warning disable CA2012 // Use ValueTasks correctly
        failing.DisposeAsync().Returns(ValueTask.FromException(new IOException("socket")));
#pragma warning restore CA2012
        var factory = Substitute.For<IMailProviderFactory>();
        factory.Supports(MailProtocol.Mock).Returns(true);
        factory.Create(Arg.Any<AccountSettings>()).Returns(failing, Substitute.For<IMailProvider>());
        await using var registry = new MailProviderRegistry([factory], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        Use(registry, account);

        await registry.ReleaseAsync(account.Id);

        Assert.NotSame(failing, Use(registry, account));
    }

    [Fact]
    public async Task Dispose_DisposesAllProviders_AndRejectsFurtherUse()
    {
        var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);
        var a = (FakeMailProvider)Use(registry, TestAccounts.Mock());
        var b = (FakeMailProvider)Use(registry, TestAccounts.Mock());

        await registry.DisposeAsync();

        Assert.True(a.Disposed);
        Assert.True(b.Disposed);
        Assert.Throws<ObjectDisposedException>(() => registry.AcquireProvider(TestAccounts.Mock()));
    }

    [Fact]
    public async Task Replacement_WhileLeased_DisposesTheOutdatedInstanceOnlyAfterTheLastLease()
    {
        await using var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        var cycle = registry.AcquireProvider(account);
        var preview = registry.AcquireProvider(account);
        var original = (FakeMailProvider)cycle.Provider;

        // A caller with different connection settings (e.g. a stale UI snapshot) gets its own instance.
        using (var stale = registry.AcquireProvider(account with { PresetId = "other-server" }))
        {
            Assert.NotSame(original, stale.Provider);
        }

        await TestWait.SettleAsync();
        Assert.False(original.Disposed);
        cycle.Dispose();
        cycle.Dispose(); // Idempotent: must not release the preview's lease.
        await TestWait.SettleAsync();
        Assert.False(original.Disposed);

        preview.Dispose();
        await TestWait.UntilAsync(() => original.Disposed, "outdated provider disposed after its last lease");
    }

    [Fact]
    public async Task Release_WhileLeased_DefersDisposal_AndHandsOutANewInstance()
    {
        await using var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);
        var account = TestAccounts.Mock();
        var lease = registry.AcquireProvider(account);
        var leased = (FakeMailProvider)lease.Provider;

        await registry.ReleaseAsync(account.Id);

        Assert.False(leased.Disposed);
        Assert.NotSame(leased, Use(registry, account));
        lease.Dispose();
        await TestWait.UntilAsync(() => leased.Disposed, "released provider disposed after its lease");
    }

    [Fact]
    public async Task Dispose_WhileLeased_DefersDisposalOfTheLeasedInstance()
    {
        var registry = new MailProviderRegistry([MockFactory()], NullLogger<MailProviderRegistry>.Instance);
        var lease = registry.AcquireProvider(TestAccounts.Mock());
        var leased = (FakeMailProvider)lease.Provider;

        await registry.DisposeAsync();

        Assert.False(leased.Disposed);
        lease.Dispose();
        await TestWait.UntilAsync(() => leased.Disposed, "provider disposed after its lease");
    }

    private static IMailProvider Use(MailProviderRegistry registry, AccountSettings account)
    {
        using var lease = registry.AcquireProvider(account);
        return lease.Provider;
    }

    private static IMailProviderFactory MockFactory()
    {
        var factory = Substitute.For<IMailProviderFactory>();
        factory.Supports(Arg.Any<MailProtocol>()).Returns(call => call.Arg<MailProtocol>() == MailProtocol.Mock);
        factory.Create(Arg.Any<AccountSettings>()).Returns(call => new FakeMailProvider(call.Arg<AccountSettings>().Id));
        return factory;
    }
}
