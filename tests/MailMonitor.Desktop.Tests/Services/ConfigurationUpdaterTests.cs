using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Configuration;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Services;

public sealed class ConfigurationUpdaterTests
{
    [Fact]
    public async Task SettingsSave_AndAccountAdd_ShareOneGate_SoNeitherChangeIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingConfigurationStore();
        using var gate = new ConfigurationWriteGate();
        using var accounts = new AccountService(
            store,
            Substitute.For<ISecretStore>(),
            Substitute.For<IMailboxCache>(),
            Substitute.For<IMailProviderRegistry>(),
            [],
            NullLogger<AccountService>.Instance,
            gate);
        using var updater = new ConfigurationUpdater(store, gate);

        // The account service loads and is held between its load and its save.
        var add = accounts.AddAsync(MainViewModelFixture.Account("Added"), ct);
        await store.FirstLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var settings = updater.UpdateGeneralAsync(g => g with { Language = "cs" }, ct);
        await Task.Delay(50, ct);
        Assert.Equal(1, store.LoadCount);
        Assert.False(settings.IsCompleted);

        store.ReleaseFirstLoad.SetResult();
        await Task.WhenAll(add, settings).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal("Added", Assert.Single(store.Current.Accounts).DisplayName);
        Assert.Equal("cs", store.Current.General.Language);
    }

    [Fact]
    public async Task UpdateUi_ReplacesOnlyTheUiSection()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = MainViewModelFixture.Account("Kept");
        var store = new InMemoryConfigurationStore { Current = new AppConfiguration { Accounts = [account] } };
        using var updater = new ConfigurationUpdater(store);

        await updater.UpdateUiAsync(ui => ui with { WindowWidth = 800 }, ct);

        Assert.Equal(800, store.Current.Ui.WindowWidth);
        Assert.Equal(account.Id, Assert.Single(store.Current.Accounts).Id);
    }

    /// <summary>The first load blocks until released, to hold a writer between its load and save.</summary>
    private sealed class BlockingConfigurationStore : IConfigurationStore
    {
        private int _loads;

        public AppConfiguration Current { get; private set; } = new();

        public int LoadCount => Volatile.Read(ref _loads);

        public TaskCompletionSource FirstLoadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstLoad { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken)
        {
            var snapshot = Current;
            if (Interlocked.Increment(ref _loads) == 1)
            {
                FirstLoadStarted.SetResult();
                await ReleaseFirstLoad.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return snapshot;
        }

        public Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
        {
            Current = configuration;
            return Task.CompletedTask;
        }
    }
}
