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
using MailMonitor.Security.Secrets;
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
        var vm = new AccountsViewModel(accounts, dialogs, new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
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
        var vm = new AccountsViewModel(accounts, dialogs, new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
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
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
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
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        vm.SelectedItem!.PollIntervalMinutes = 0;

        Assert.NotNull(vm.SelectedItem.Validate());
    }

    [Fact]
    public async Task Add_account_delegates_to_the_wizard_launcher_and_selects_the_new_account()
    {
        var existing = MainViewModelFixture.Account("Personal");
        var added = MainViewModelFixture.Account("Added");
        List<AccountSettings> list = [existing];
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>(list.ToList()));
        var wizard = Substitute.For<IAccountWizardLauncher>();
        wizard.AddAccountAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            list.Add(added);
            return Task.FromResult<AccountSettings?>(added);
        });
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), wizard, Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.AddAccountCommand.ExecuteAsync(null);

        await wizard.Received(1).AddAccountAsync(Arg.Any<CancellationToken>());
        Assert.Equal(added.Id, vm.SelectedItem?.Id);
        Assert.Equal(2, vm.Items.Count);
        Assert.False(vm.IsError);
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Accounts_Added, vm.StatusText);
    }

    [Fact]
    public async Task Cancelled_wizard_changes_nothing()
    {
        var existing = MainViewModelFixture.Account("Personal");
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([existing]));
        var wizard = Substitute.For<IAccountWizardLauncher>();
        wizard.AddAccountAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<AccountSettings?>(null));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), wizard, Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.AddAccountCommand.ExecuteAsync(null);

        Assert.Equal(existing.Id, vm.SelectedItem?.Id);
        Assert.False(vm.HasStatus);
    }

    [Fact]
    public async Task Failing_wizard_reports_an_error_without_details()
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([]));
        var wizard = Substitute.For<IAccountWizardLauncher>();
        wizard.AddAccountAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("secret detail"));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), wizard, Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.AddAccountCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Accounts_Error, vm.StatusText);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task Empty_and_selection_states_follow_the_list()
    {
        var account = MainViewModelFixture.Account("Personal");
        List<AccountSettings> list = [];
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>(list.ToList()));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);

        await vm.LoadAsync(Ct);
        Assert.True(vm.IsEmpty);
        Assert.False(vm.HasItems);
        Assert.False(vm.HasSelection);
        Assert.False(vm.ShowSelectionPrompt);

        list.Add(account);
        await vm.LoadAsync(Ct);
        Assert.False(vm.IsEmpty);
        Assert.True(vm.HasSelection);

        vm.SelectedItem = null;
        Assert.True(vm.ShowSelectionPrompt);
        Assert.False(vm.IsConnectionTestAvailable);
    }

    [Fact]
    public void Editor_summarizes_the_connection_without_inventing_values()
    {
        var mock = MainViewModelFixture.Account("Demo") with { Protocol = MailProtocol.Mock, AccessMode = AccessMode.ReadOnly, IsEnabled = false };
        var imap = MainViewModelFixture.Account("Work") with
        {
            Protocol = MailProtocol.Imap,
            AccessMode = AccessMode.Manage,
            Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
            UserName = "user\u202E@example.com",
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
        };
        var options = new[]
        {
            new Option<AccessMode>(AccessMode.ReadOnly, "ro"),
            new Option<AccessMode>(AccessMode.Manage, "rw"),
        };

        var demo = new AccountEditorViewModel(mock, options);
        var work = new AccountEditorViewModel(imap, options);

        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Accounts_NotApplicable, demo.ServerText);
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Accounts_NotSet, demo.UserNameText);
        Assert.Equal(MailMonitor.Desktop.Themes.IconKeys.Pause, demo.StatusIconKey);
        Assert.Equal("imap.example.com:993", work.ServerText);
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.Security_ImplicitTls, work.SecurityText);
        Assert.Equal(MailMonitor.Desktop.Resources.Strings.AuthKind_Password, work.AuthenticationText);
        Assert.DoesNotContain('\u202E', work.UserNameText);
        Assert.Null(work.StatusIconKey);
        Assert.Contains(MailMonitor.Desktop.Resources.Strings.Protocol_Imap, work.CaptionText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_demo_account_uses_the_mock_protocol()
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([]));
        accounts.AddAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);

        await vm.AddAccountCommand.ExecuteAsync(null);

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
    public void Secret_store_status_is_localized_and_keeps_the_technical_detail_on_its_own_line()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("cs");

            var memory = DiagnosticsViewModel.DescribeSecretStore(new SecretStoreStatus(
                SecretStoreAvailability.Available,
                MailMonitor.Security.Secrets.InMemorySecretStore.BackendName,
                "Secrets are kept in memory only and are lost when the application exits."));
            Assert.Equal(
                string.Join(Environment.NewLine,
                    "Úložiště tajných údajů: jen v paměti (neukládá se) – dostupné.",
                    "Hesla jsou jen v paměti a po ukončení aplikace se ztratí."),
                memory);
            Assert.DoesNotContain("Secrets are kept", memory, StringComparison.Ordinal);

            var broken = DiagnosticsViewModel.DescribeSecretStore(new SecretStoreStatus(
                SecretStoreAvailability.Unavailable,
                "Secret Service (libsecret)",
                "The storage self-test failed (IOException).\u202E"));
            var lines = broken.Split(Environment.NewLine);
            Assert.Equal("Úložiště tajných údajů: Secret Service (libsecret) – nedostupné.", lines[0]);
            Assert.Equal(Strings.SecretStore_Explain_Unavailable, lines[1]);
            Assert.StartsWith("Technické podrobnosti: The storage self-test failed (IOException).", lines[2], StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", broken, StringComparison.Ordinal);
            Assert.Equal(3, lines.Length);

            var ok = DiagnosticsViewModel.DescribeSecretStore(new SecretStoreStatus(SecretStoreAvailability.Available, "Windows DPAPI (current user)", null));
            Assert.Equal("Úložiště tajných údajů: Windows DPAPI (aktuální uživatel) – dostupné.", ok);
        }
        finally
        {
            Strings.Culture = previous;
        }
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
