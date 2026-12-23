using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// The account tabs layout: persistence of <see cref="GeneralSettings.NavigationLayout"/>, the tab selection mirroring the
/// tree selection (both ways), the folder combo box, Ctrl+Tab and the view-state restore in the tabs layout.
/// </summary>
public sealed class AccountTabsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MainViewModelFixture TwoAccounts(out AccountSettings personal, out AccountSettings work)
    {
        // Every folder is monitored, so the folder tree lists Inbox ("inbox" scope) and Lists ("Lists" scope).
        personal = MainViewModelFixture.Account("Personal") with { MonitorAllFolders = true };
        work = MainViewModelFixture.Account("Work") with { MonitorAllFolders = true };
        var fixture = new MainViewModelFixture(personal, work);
        fixture.Folders.Add(new MailFolder("Lists", "Lists", FolderRole.None, FolderKind.Folder));
        return fixture;
    }

    private static AccountNodeViewModel AccountNode(MainWindowViewModel vm, AccountSettings account) =>
        vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == account.Id);

    private static async Task<MainWindowViewModel> CreateTabsAsync(MainViewModelFixture fixture)
    {
        fixture.ConfigurationStore.Current = fixture.ConfigurationStore.Current with
        {
            General = fixture.ConfigurationStore.Current.General with { NavigationLayout = NavigationLayout.Tabs },
        };
        var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        return vm;
    }

    [Fact]
    public async Task The_side_panel_is_the_default_and_an_old_file_keeps_it()
    {
        var fixture = TwoAccounts(out _, out _);
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.Equal(NavigationLayout.SidePanel, vm.NavigationLayout);
        Assert.True(vm.IsSidePanelLayout);
        Assert.False(vm.IsTabsLayout);
        Assert.False(vm.ShowTabFolderPicker);
        Assert.False(vm.NextAccountTabCommand.CanExecute(null));
        Assert.Equal(0, fixture.ConfigurationStore.SaveCount);
    }

    [Fact]
    public async Task The_layout_is_loaded_from_the_settings_and_the_toggle_saves_it()
    {
        var fixture = TwoAccounts(out _, out _);
        using (var vm = await CreateTabsAsync(fixture))
        {
            Assert.True(vm.IsTabsLayout);
            Assert.True(vm.NextAccountTabCommand.CanExecute(null));

            await vm.ToggleAccountTabsCommand.ExecuteAsync(null);

            Assert.False(vm.IsTabsLayout);
            Assert.Equal(NavigationLayout.SidePanel, fixture.ConfigurationStore.Current.General.NavigationLayout);

            await vm.ToggleAccountTabsCommand.ExecuteAsync(null);
            Assert.Equal(NavigationLayout.Tabs, fixture.ConfigurationStore.Current.General.NavigationLayout);
        }

        // Restart: the saved layout applies.
        using var restarted = fixture.Create();
        await restarted.InitializeAsync(Ct);
        Assert.True(restarted.IsTabsLayout);
    }

    [Fact]
    public async Task A_layout_saved_in_the_settings_window_applies_live()
    {
        var fixture = TwoAccounts(out _, out _);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await fixture.Configuration.UpdateGeneralAsync(g => g with { NavigationLayout = NavigationLayout.Tabs }, Ct);

        Assert.True(vm.IsTabsLayout);
    }

    [Fact]
    public async Task A_failed_save_keeps_the_layout_for_this_session_and_reports_it()
    {
        var fixture = TwoAccounts(out _, out _);
        var store = Substitute.For<IConfigurationStore>();
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new AppConfiguration()));
        store.SaveAsync(Arg.Any<AppConfiguration>(), Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("disk full"));
        using var updater = new ConfigurationUpdater(store);
        using var vm = new MainWindowViewModelFactory(fixture, updater).Create();
        await vm.InitializeAsync(Ct);

        await vm.ToggleAccountTabsCommand.ExecuteAsync(null);

        Assert.True(vm.IsTabsLayout);
        Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
    }

    [Fact]
    public async Task The_tabs_are_all_accounts_and_every_account_in_order()
    {
        var fixture = TwoAccounts(out var personal, out var work);
        using var vm = await CreateTabsAsync(fixture);

        Assert.Collection(
            vm.AccountTabs,
            tab => Assert.IsType<AllAccountsNodeViewModel>(tab),
            tab => Assert.Equal(personal.Id, tab.AccountId),
            tab => Assert.Equal(work.Id, tab.AccountId));
        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedTab);
    }

    [Fact]
    public async Task Selecting_a_tab_selects_the_same_node_as_the_tree_and_back()
    {
        var fixture = TwoAccounts(out var personal, out var work);
        using var vm = await CreateTabsAsync(fixture);
        var workNode = AccountNode(vm, work);

        vm.SelectedTab = workNode;

        Assert.Same(workNode, vm.SelectedNode);
        await vm.LastReload;
        Assert.Equal([work.Id], fixture.Queries[^1].Accounts);

        // The tree (or a restore) selects a node: the tab follows.
        var personalNode = AccountNode(vm, personal);
        vm.SelectedNode = personalNode;
        Assert.Same(personalNode, vm.SelectedTab);

        vm.SelectedNode = vm.Navigation[0];
        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedTab);
        Assert.False(vm.ShowTabFolderPicker);
    }

    [Fact]
    public async Task A_folder_tree_account_shows_the_folder_combo_and_a_folder_can_be_chosen()
    {
        var fixture = TwoAccounts(out var personal, out _);
        using var vm = await CreateTabsAsync(fixture);
        var node = AccountNode(vm, personal);

        vm.SelectedTab = node;
        await node.FolderLoad;

        Assert.True(vm.ShowTabFolderPicker);
        Assert.Equal([Strings.Tabs_AllFolders, Strings.Folder_Inbox, "Lists"], vm.TabFolderOptions.Select(o => o.Name));
        Assert.Same(node, vm.SelectedTabFolder?.Node);

        vm.SelectedTabFolder = vm.TabFolderOptions[2];

        var folder = Assert.IsType<FolderNodeViewModel>(vm.SelectedNode);
        Assert.Equal("Lists", folder.Folder.Id);
        Assert.Same(node, vm.SelectedTab);
        await vm.LastReload;
        Assert.Equal("Lists", fixture.Queries[^1].FolderId);

        // Back to the whole account.
        vm.SelectedTabFolder = vm.TabFolderOptions[0];
        Assert.Same(node, vm.SelectedNode);
    }

    [Fact]
    public async Task A_folder_selected_in_the_tree_selects_its_account_tab_and_the_combo_entry()
    {
        var fixture = TwoAccounts(out var personal, out _);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = AccountNode(vm, personal);
        node.IsExpanded = true;
        await node.FolderLoad;
        var inbox = node.Children.OfType<FolderNodeViewModel>().First();

        vm.SelectedNode = inbox;
        vm.NavigationLayout = NavigationLayout.Tabs;

        Assert.Same(node, vm.SelectedTab);
        Assert.Same(inbox, vm.SelectedTabFolder?.Node);
        Assert.True(vm.ShowTabFolderPicker);

        // Switching back keeps the selection.
        vm.NavigationLayout = NavigationLayout.SidePanel;
        Assert.Same(inbox, vm.SelectedNode);
        Assert.False(vm.ShowTabFolderPicker);
    }

    [Fact]
    public async Task A_flat_account_has_no_folder_combo()
    {
        var personal = MainViewModelFixture.Account("Personal") with { View = new AccountViewSettings { FolderDisplay = FolderDisplayMode.Flat } };
        var fixture = new MainViewModelFixture(personal);
        using var vm = await CreateTabsAsync(fixture);

        vm.SelectedTab = AccountNode(vm, personal);

        Assert.False(vm.ShowTabFolderPicker);
        Assert.Empty(vm.TabFolderOptions);
    }

    [Fact]
    public async Task Next_and_previous_tab_wrap_around()
    {
        var fixture = TwoAccounts(out var personal, out var work);
        using var vm = await CreateTabsAsync(fixture);

        vm.NextAccountTabCommand.Execute(null);
        Assert.Equal(personal.Id, vm.SelectedTab?.AccountId);
        vm.NextAccountTabCommand.Execute(null);
        Assert.Equal(work.Id, vm.SelectedTab?.AccountId);
        vm.NextAccountTabCommand.Execute(null);
        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedTab);
        vm.PreviousAccountTabCommand.Execute(null);
        Assert.Equal(work.Id, vm.SelectedNode?.AccountId);
    }

    [Fact]
    public async Task A_cleared_tab_selection_is_restored_from_the_selected_node()
    {
        var fixture = TwoAccounts(out _, out var work);
        using var vm = await CreateTabsAsync(fixture);
        var workNode = AccountNode(vm, work);
        vm.SelectedTab = workNode;

        // What the tab strip does while its items change.
        vm.SelectedTab = null;

        Assert.Same(workNode, vm.SelectedTab);
        Assert.Same(workNode, vm.SelectedNode);
    }

    [Fact]
    public async Task The_saved_folder_is_restored_in_the_tabs_layout()
    {
        var fixture = TwoAccounts(out var personal, out _);
        fixture.ConfigurationStore.Current = new AppConfiguration
        {
            General = new GeneralSettings { NavigationLayout = NavigationLayout.Tabs },
            Ui = new UiPreferences { SelectedNavigation = new NavigationSelection { AccountId = personal.Id, FolderId = "Lists" } },
        };
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);
        await vm.FolderRestore;

        var folder = Assert.IsType<FolderNodeViewModel>(vm.SelectedNode);
        Assert.Equal("Lists", folder.FolderId);
        Assert.Equal(personal.Id, vm.SelectedTab?.AccountId);
        Assert.Same(folder, vm.SelectedTabFolder?.Node);
        Assert.Equal(0, fixture.ConfigurationStore.SaveCount);
    }

    [Fact]
    public async Task Removing_the_selected_account_falls_back_to_the_all_accounts_tab()
    {
        var fixture = TwoAccounts(out _, out var work);
        using var vm = await CreateTabsAsync(fixture);
        vm.SelectedTab = AccountNode(vm, work);

        fixture.AccountList = [.. fixture.AccountList.Where(a => a.Id != work.Id)];
        fixture.Accounts.AccountsChanged += Raise.Event();
        // The tabs are replaced before the selection falls back.
        await WaitUntilAsync(() => vm.AccountTabs.Count == 2 && vm.SelectedTab is AllAccountsNodeViewModel);

        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedTab);
        Assert.Equal(2, vm.AccountTabs.Count);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(10, CancellationToken.None);
        }

        await Task.Delay(20, CancellationToken.None);
    }

    /// <summary>Builds the view model with another configuration updater (save failures).</summary>
    private sealed class MainWindowViewModelFactory(MainViewModelFixture fixture, ConfigurationUpdater updater)
    {
        public MainWindowViewModel Create() => new(
            fixture.Accounts,
            fixture.Sync,
            fixture.Operations,
            fixture.Providers,
            fixture.Cache,
            fixture.SecretStore,
            updater,
            new MailMonitor.Security.Content.SafeMessageReader(new MailMonitor.Security.Links.LinkInspector(), fixture.Time),
            fixture.Launcher,
            fixture.Dialogs,
            fixture.Clipboard,
            fixture.Navigator,
            fixture.Wizard,
            new ImmediateDispatcher(),
            fixture.Notifier,
            fixture.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MainWindowViewModel>.Instance);
    }
}
