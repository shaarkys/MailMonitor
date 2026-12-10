using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

public sealed class SettingsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Save_replaces_only_general_settings_and_keeps_accounts_saved_meanwhile()
    {
        var store = new InMemoryConfigurationStore();
        var concurrentAccount = MainViewModelFixture.Account("Added elsewhere");
        var sync = Substitute.For<ISyncCoordinator>();
        GeneralSettings? applied = null;
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), sync, s => applied = s, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        // Another writer adds an account after the dialog loaded its values.
        store.Current = store.Current with { Accounts = [concurrentAccount] };
        vm.SelectedTheme = vm.ThemeOptions.Single(o => o.Value == ThemePreference.Dark);
        vm.CompactMode = false;
        vm.MaxConcurrentSyncsValue = 2;
        vm.DoNotDisturbEnabled = true;
        vm.DoNotDisturbFrom = new TimeSpan(22, 30, 15);
        vm.DoNotDisturbUntil = new TimeSpan(6, 0, 0);
        var saved = false;
        vm.Saved += (_, _) => saved = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(saved);
        Assert.Single(store.Current.Accounts, a => a.Id == concurrentAccount.Id);
        Assert.Equal(ThemePreference.Dark, store.Current.General.Theme);
        Assert.False(store.Current.General.CompactMode);
        Assert.Equal(2, store.Current.General.MaxConcurrentSyncs);
        Assert.Equal(new TimeOnly(22, 30), store.Current.General.DoNotDisturbFrom);
        Assert.Equal(new TimeOnly(6, 0), store.Current.General.DoNotDisturbUntil);
        Assert.Equal(ThemePreference.Dark, applied?.Theme);
        await sync.Received(1).ReloadAccountsAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(17, 30)]
    [InlineData(4, 0)]
    [InlineData(4, 4000)]
    public async Task Invalid_numbers_are_rejected_without_saving(int concurrent, int retention)
    {
        var store = new InMemoryConfigurationStore();
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        vm.MaxConcurrentSyncsValue = concurrent;
        vm.CacheRetentionDays = retention;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public async Task Do_not_disturb_requires_different_start_and_end()
    {
        var store = new InMemoryConfigurationStore();
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        vm.DoNotDisturbEnabled = true;
        vm.DoNotDisturbFrom = new TimeSpan(8, 0, 0);
        vm.DoNotDisturbUntil = new TimeSpan(8, 0, 0);

        Assert.NotNull(vm.Validate());
    }

    [Fact]
    public async Task Language_change_flags_restart()
    {
        var store = new InMemoryConfigurationStore();
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        Assert.False(vm.IsRestartRequired);

        vm.SelectedLanguage = vm.LanguageOptions.Single(o => o.Value == "cs");

        Assert.True(vm.IsRestartRequired);
    }

    [Fact]
    public async Task Save_failure_is_reported()
    {
        var store = Substitute.For<IConfigurationStore>();
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new AppConfiguration()));
        store.SaveAsync(default!, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new IOException("disk full"));
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
    }
}

public sealed class AccountsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Remove_requires_confirmation()
    {
        var account = MainViewModelFixture.Account("Personal");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        var dialogs = Substitute.For<IDialogService>();
        dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        var vm = new AccountsViewModel(accounts, dialogs, NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.RemoveCommand.ExecuteAsync(null);
        await accounts.DidNotReceiveWithAnyArgs().RemoveAsync(default, TestContext.Current.CancellationToken);

        dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        await vm.RemoveCommand.ExecuteAsync(null);
        await accounts.Received(1).RemoveAsync(account.Id, Arg.Any<CancellationToken>());
        await dialogs.Received().ConfirmAsync(Arg.Any<string>(), Arg.Is<string>(m => m.Contains("Personal", StringComparison.Ordinal)), Arg.Any<string>(), true);
    }

    [Fact]
    public async Task Partial_cleanup_failure_is_reported_as_error()
    {
        var account = MainViewModelFixture.Account("Personal");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        accounts.RemoveAsync(default, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new AccountCleanupException(account.Id, [AccountCleanupStep.DeleteCachedData], [new IOException("locked")]));
        var dialogs = Substitute.For<IDialogService>();
        dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        var vm = new AccountsViewModel(accounts, dialogs, NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.RemoveCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.Contains(DisplayFormat.CleanupStep(AccountCleanupStep.DeleteCachedData), vm.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(AccountCleanupException.Describe(AccountCleanupStep.DeleteCachedData), vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_validates_and_updates_the_edited_fields()
    {
        var account = MainViewModelFixture.Account("Personal");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        accounts.UpdateAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        var editor = vm.SelectedItem!;

        editor.DisplayName = "   ";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsError);
        await accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, TestContext.Current.CancellationToken);

        editor.DisplayName = "  Renamed ";
        editor.SelectedAccessMode = vm.AccessModeOptions.Single(o => o.Value == AccessMode.ReadOnly);
        editor.PollIntervalMinutes = 7;
        editor.SelectedColor = AccountsViewModel.Palette[3];
        await vm.SaveCommand.ExecuteAsync(null);

        await accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => a.Id == account.Id && a.DisplayName == "Renamed" && a.AccessMode == AccessMode.ReadOnly
                && a.PollInterval == TimeSpan.FromMinutes(7) && a.Color == AccountsViewModel.Palette[3].Hex),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Poll_interval_below_minimum_is_rejected()
    {
        var account = MainViewModelFixture.Account("Personal");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        vm.SelectedItem!.PollIntervalMinutes = 0;

        Assert.NotNull(vm.SelectedItem.Validate());
    }

    [Fact]
    public async Task Add_demo_account_uses_the_mock_protocol()
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([]));
        accounts.AddAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.AddDemoAccountCommand.ExecuteAsync(null);

        await accounts.Received(1).AddAsync(Arg.Is<AccountSettings>(a => a.Protocol == MailProtocol.Mock), Arg.Any<CancellationToken>());
    }
}

public sealed class DiagnosticsViewModelTests
{
    [Fact]
    public async Task Copied_report_is_redacted()
    {
        var account = MainViewModelFixture.Account("alice.private@example.com");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        var cache = Substitute.For<IMailboxCache>();
        cache.GetStatusAsync(account.Id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<AccountRuntimeStatus?>(new AccountRuntimeStatus
        {
            AccountId = account.Id,
            State = AccountConnectionState.Error,
            LastError = "AuthenticationFailed: password=hunter2 rejected for alice.private@example.com",
            ConsecutiveFailures = 3,
        }));
        cache.GetStatisticsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new CacheStatistics(10, 8192, 1, "3.54.0")));
        var providers = Substitute.For<IMailProviderRegistry>();
        providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ =>
        {
            var provider = Substitute.For<IMailProvider>();
            provider.Capabilities.Returns(ProviderCapabilities.Folders | ProviderCapabilities.MarkReadUnread);
            return new MailProviderLease(provider);
        });
        var secrets = Substitute.For<ISecretStore>();
        secrets.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "DPAPI", null)));
        var root = Path.Combine(Path.GetTempPath(), "mm-diag-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths("MailMonitor", root, true, Path.Combine(root, "c"), Path.Combine(root, "d"), Path.Combine(root, "l"), Path.Combine(root, "s"));
        var platform = Substitute.For<IPlatformInfo>();
        platform.OperatingSystem.Returns("TestOS");
        platform.Architecture.Returns("X64");
        var clipboard = Substitute.For<IClipboardService>();
        var vm = new DiagnosticsViewModel(accounts, cache, providers, secrets, paths, platform, clipboard, new FakeTimeProvider(), NullLogger<DiagnosticsViewModel>.Instance);

        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.CopyReportCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.Accounts);
        Assert.Equal(3, row.ConsecutiveFailures);
        Assert.Contains("MarkReadUnread", row.Capabilities, StringComparison.Ordinal);
        Assert.Contains("3.54.0", vm.CacheText, StringComparison.Ordinal);
        var copied = (string)clipboard.ReceivedCalls().Single().GetArguments()[0]!;
        Assert.DoesNotContain("hunter2", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("alice.private@example.com", copied, StringComparison.Ordinal);
        Assert.Contains("TestOS", copied, StringComparison.Ordinal);

        // The data folders live under the user profile (temp directory here): the OS account name must not leak.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Contains(root, vm.PathsText, StringComparison.Ordinal);
        if (root.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
        {
            Assert.DoesNotContain(profile, copied, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), copied, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void User_profile_paths_are_replaced_by_the_most_specific_placeholder()
    {
        var separator = Path.DirectorySeparatorChar;
        var profile = $"{separator}home{separator}jan.novak";
        var local = $"{profile}{separator}AppData{separator}Local";
        var text = $"Data: {local}{separator}MailMonitor{separator}Data{Environment.NewLine}Docs: {profile}{separator}Documents";

        var abbreviated = DiagnosticsViewModel.AbbreviateUserPaths(text, [new(profile, "%USERPROFILE%"), new(local + separator, "%LOCALAPPDATA%")]);

        Assert.DoesNotContain("jan.novak", abbreviated, StringComparison.Ordinal);
        Assert.Contains($"%LOCALAPPDATA%{separator}MailMonitor{separator}Data", abbreviated, StringComparison.Ordinal);
        Assert.Contains($"%USERPROFILE%{separator}Documents", abbreviated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Last_error_is_shown_as_a_localized_category_with_the_detail_as_secondary_text()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("cs");
            var account = MainViewModelFixture.Account("Práce");
            var accounts = Substitute.For<IAccountService>();
            accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
            var cache = Substitute.For<IMailboxCache>();
            cache.GetStatusAsync(account.Id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<AccountRuntimeStatus?>(new AccountRuntimeStatus
            {
                AccountId = account.Id,
                State = AccountConnectionState.Error,
                LastError = "Network: Connection reset by peer.",
            }));
            cache.GetStatisticsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new CacheStatistics(0, 0, 1, "3")));
            var secrets = Substitute.For<ISecretStore>();
            secrets.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "DPAPI", null)));
            var root = Path.Combine(Path.GetTempPath(), "mm-diag-" + Guid.NewGuid().ToString("N"));
            var paths = new AppPaths("MailMonitor", root, true, root, root, root, root);
            var providers = Substitute.For<IMailProviderRegistry>();
            providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ => new MailProviderLease(Substitute.For<IMailProvider>()));
            var vm = new DiagnosticsViewModel(
                accounts, cache, providers, secrets, paths, Substitute.For<IPlatformInfo>(),
                Substitute.For<IClipboardService>(), new FakeTimeProvider(), NullLogger<DiagnosticsViewModel>.Instance);

            await vm.RefreshCommand.ExecuteAsync(null);

            var row = Assert.Single(vm.Accounts);
            Assert.StartsWith(Strings.Error_Category_Network, row.LastError, StringComparison.Ordinal);
            Assert.Contains("Connection reset by peer.", row.LastError, StringComparison.Ordinal);
            Assert.DoesNotContain("Network:", row.LastError, StringComparison.Ordinal);
            Assert.DoesNotContain(" diagnostics (", vm.BuildReport(), StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }
}
