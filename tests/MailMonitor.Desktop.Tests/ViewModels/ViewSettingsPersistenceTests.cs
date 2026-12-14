using System.Text.Json.Nodes;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Reading settings, per-account view settings and "all folders" monitoring: editing, saving and loading.</summary>
public sealed class ViewSettingsPersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mm-view-tests-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ConfigPath => Path.Combine(_root, "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Settings_window_loads_and_saves_the_open_mode()
    {
        var store = new InMemoryConfigurationStore
        {
            Current = new AppConfiguration { General = new GeneralSettings { MessageOpenMode = MessageOpenMode.SingleClickOpensWindow } },
        };
        GeneralSettings? applied = null;
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), s => applied = s, NullLogger<SettingsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        Assert.Equal(MessageOpenMode.SingleClickOpensWindow, vm.SelectedOpenMode.Value);
        Assert.Equal(3, vm.OpenModeOptions.Count);

        vm.SelectedOpenMode = vm.OpenModeOptions.Single(o => o.Value == MessageOpenMode.PreviewPaneOnly);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(MessageOpenMode.PreviewPaneOnly, store.Current.General.MessageOpenMode);
        Assert.Equal(MessageOpenMode.PreviewPaneOnly, applied?.MessageOpenMode);
    }

    [Fact]
    public async Task Settings_window_shows_the_default_for_an_undefined_open_mode()
    {
        var store = new InMemoryConfigurationStore
        {
            Current = new AppConfiguration { General = new GeneralSettings { MessageOpenMode = (MessageOpenMode)17 } },
        };
        var vm = new SettingsViewModel(new ConfigurationUpdater(store), Substitute.For<ISyncCoordinator>(), _ => { }, NullLogger<SettingsViewModel>.Instance);

        await vm.LoadAsync(Ct);

        Assert.Equal(MessageOpenMode.DoubleClickOpensWindow, vm.SelectedOpenMode.Value);
    }

    [Fact]
    public async Task Saving_the_open_mode_in_settings_updates_the_main_window()
    {
        var fixture = new MainViewModelFixture(MainViewModelFixture.Account("A"));
        using var main = fixture.Create();
        await main.InitializeAsync(Ct);
        var settings = new SettingsViewModel(fixture.Configuration, fixture.Sync, _ => { }, NullLogger<SettingsViewModel>.Instance);
        await settings.LoadAsync(Ct);

        settings.SelectedOpenMode = settings.OpenModeOptions.Single(o => o.Value == MessageOpenMode.SingleClickOpensWindow);
        await settings.SaveCommand.ExecuteAsync(null);

        Assert.Equal(MessageOpenMode.SingleClickOpensWindow, main.OpenMode);
    }

    [Fact]
    public async Task Accounts_window_edits_the_view_and_all_folder_settings_of_an_imap_account()
    {
        var account = Imap();
        var (vm, accounts) = await CreateAccountsAsync(account);
        var editor = vm.SelectedItem!;
        Assert.True(editor.HasViewOptions);
        Assert.False(editor.MonitorAllFolders);
        Assert.True(editor.IsExplicitFolderSelectionEnabled);

        editor.SelectedFolderDisplay = editor.FolderDisplayOptions.Single(o => o.Value == FolderDisplayMode.Flat);
        editor.SelectedReadFilter = editor.ReadFilterOptions.Single(o => o.Value == ReadStateFilter.ReadOnly);
        editor.FlaggedOnly = true;
        editor.MonitorAllFolders = true;
        editor.IncludeJunk = true;
        Assert.False(editor.IsExplicitFolderSelectionEnabled);
        await vm.SaveCommand.ExecuteAsync(null);

        await accounts.Received(1).UpdateAsync(
            Arg.Is<AccountSettings>(a => a.Id == account.Id
                && a.MonitorAllFolders
                && a.AllFolders == new AllFoldersMonitoringOptions { IncludeJunk = true }
                && a.View == new AccountViewSettings { FolderDisplay = FolderDisplayMode.Flat, ReadFilter = ReadStateFilter.ReadOnly, FlaggedOnly = true }),
            Arg.Any<CancellationToken>());
        Assert.Contains("200", AccountEditorViewModel.MonitorAllFoldersHelp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pop3_account_hides_the_folder_options_and_never_saves_monitor_all_folders()
    {
        var account = Imap() with { Protocol = MailProtocol.Pop3, MonitorAllFolders = true };
        var (vm, accounts) = await CreateAccountsAsync(account);
        var editor = vm.SelectedItem!;
        Assert.False(editor.HasViewOptions);
        editor.DisplayName = "Renamed";

        await vm.SaveCommand.ExecuteAsync(null);

        await accounts.Received(1).UpdateAsync(Arg.Is<AccountSettings>(a => !a.MonitorAllFolders), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Select_account_selects_the_account_for_the_navigation_context_menu()
    {
        var first = Imap();
        var second = Imap() with { DisplayName = "Second" };
        var (vm, _) = await CreateAccountsAsync(first, second);

        Assert.True(await vm.SelectAccountAsync(second.Id));
        Assert.Equal(second.Id, vm.SelectedItem!.Id);
        Assert.False(await vm.SelectAccountAsync(AccountId.New()));
        Assert.Equal(second.Id, vm.SelectedItem!.Id);
    }

    [Fact]
    public async Task New_settings_round_trip_through_the_json_store_with_enum_names()
    {
        var account = Imap() with
        {
            MonitorAllFolders = true,
            AllFolders = new AllFoldersMonitoringOptions { IncludeTrash = true, IncludeDrafts = true },
            View = new AccountViewSettings { FolderDisplay = FolderDisplayMode.Flat, ReadFilter = ReadStateFilter.UnreadOnly, FlaggedOnly = true },
        };
        var configuration = new AppConfiguration
        {
            General = new GeneralSettings { MessageOpenMode = MessageOpenMode.PreviewPaneOnly },
            Ui = new UiPreferences { MessageWindow = new WindowPlacement { X = 10, Y = 20, Width = 900, Height = 650, Maximized = true } },
            Accounts = [account],
        };
        using (var store = CreateStore())
        {
            await store.SaveAsync(configuration, Ct);
        }

        var json = JsonNode.Parse(await File.ReadAllTextAsync(ConfigPath, Ct))!;
        Assert.Equal("PreviewPaneOnly", json["general"]!["messageOpenMode"]!.GetValue<string>());
        var savedAccount = json["accounts"]![0]!;
        Assert.Equal("Flat", savedAccount["view"]!["folderDisplay"]!.GetValue<string>());
        Assert.Equal("UnreadOnly", savedAccount["view"]!["readFilter"]!.GetValue<string>());
        Assert.True(savedAccount["monitorAllFolders"]!.GetValue<bool>());

        using var reader = CreateStore();
        var loaded = await reader.LoadAsync(Ct);
        Assert.Equal(MessageOpenMode.PreviewPaneOnly, loaded.General.MessageOpenMode);
        Assert.Equal(configuration.Ui.MessageWindow, loaded.Ui.MessageWindow);
        var loadedAccount = Assert.Single(loaded.Accounts);
        Assert.True(loadedAccount.MonitorAllFolders);
        Assert.Equal(account.AllFolders, loadedAccount.AllFolders);
        Assert.Equal(account.View, loadedAccount.View);
    }

    [Fact]
    public async Task Settings_file_without_the_new_fields_loads_with_the_defaults()
    {
        var id = AccountId.New();
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(
            ConfigPath,
            $$"""
            {
              "schemaVersion": 1,
              "general": { "theme": "Dark" },
              "ui": { "windowWidth": 1200 },
              "accounts": [ { "id": "{{id}}", "displayName": "Old", "protocol": "Imap", "monitoredFolders": [ "INBOX", "Work" ],
                "server": { "host": "imap.example.org", "port": 993, "security": "ImplicitTls" } } ]
            }
            """,
            Ct);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(Ct);

        Assert.Equal(MessageOpenMode.DoubleClickOpensWindow, loaded.General.MessageOpenMode);
        Assert.Null(loaded.Ui.MessageWindow);
        var account = Assert.Single(loaded.Accounts);
        Assert.False(account.MonitorAllFolders);
        Assert.Equal(new AllFoldersMonitoringOptions(), account.AllFolders);
        Assert.Equal(new AccountViewSettings(), account.View);
        Assert.Equal(FolderDisplayMode.FolderTree, account.View.FolderDisplay);
        Assert.Equal(ReadStateFilter.All, account.View.ReadFilter);
        Assert.Equal(["INBOX", "Work"], account.MonitoredFolders);
    }

    [Theory]
    [InlineData("\"general\": { \"messageOpenMode\": 1 }, \"accounts\": [ ACCOUNT ]", "")]
    [InlineData("\"accounts\": [ ACCOUNT ]", ", \"view\": { \"readFilter\": 2 }")]
    [InlineData("\"accounts\": [ ACCOUNT ]", ", \"view\": { \"folderDisplay\": 7 }")]
    public async Task Integer_values_of_the_new_enums_are_rejected_like_every_configuration_enum(string body, string accountExtra)
    {
        var id = AccountId.New();
        var account = $$"""{ "id": "{{id}}", "displayName": "Old", "protocol": "Imap" {{accountExtra}} }""";
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(ConfigPath, "{ \"schemaVersion\": 1, " + body.Replace("ACCOUNT", account, StringComparison.Ordinal) + " }", Ct);
        using var store = CreateStore();

        var loaded = await store.LoadAsync(Ct);

        // The file is treated as corrupt (quarantined, no backup here), so the defaults are used.
        Assert.Empty(loaded.Accounts);
        Assert.Equal(MessageOpenMode.DoubleClickOpensWindow, loaded.General.MessageOpenMode);
        Assert.NotEmpty(Directory.GetFiles(_root, "settings.json.corrupt-*"));
    }

    private JsonConfigurationStore CreateStore() => new(ConfigPath, TimeProvider.System, NullLogger<JsonConfigurationStore>.Instance);

    private static AccountSettings Imap() => new()
    {
        Id = AccountId.New(),
        DisplayName = "IMAP",
        Protocol = MailProtocol.Imap,
        AccessMode = AccessMode.Manage,
        Server = new ServerEndpoint("imap.example.org", 993, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
    };

    private static async Task<(AccountsViewModel Vm, IAccountService Accounts)> CreateAccountsAsync(params AccountSettings[] list)
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>(list));
        accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));
        var vm = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), new DemoWizardLauncher(accounts), Substitute.For<IConnectionTester>(), new InMemorySecretStore(), NullLogger<AccountsViewModel>.Instance);
        await vm.LoadAsync(Ct);
        return (vm, accounts);
    }
}
