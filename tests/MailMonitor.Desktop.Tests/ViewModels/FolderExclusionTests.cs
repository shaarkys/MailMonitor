using Avalonia.Media;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Excluding a folder, grouping by folder, "Check now" and the colour band of the account list.</summary>
public sealed class FolderExclusionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MainViewModelFixture Fixture(Func<AccountSettings, AccountSettings>? customize = null)
    {
        var account = MainViewModelFixture.Account("Office") with { Protocol = MailProtocol.Imap, MonitorAllFolders = true };
        var fixture = new MainViewModelFixture(customize?.Invoke(account) ?? account);
        fixture.Folders.Add(new MailFolder("Lists", "Lists", FolderRole.None, FolderKind.Folder));
        fixture.Accounts.UpdateAsync(default!, Ct).ReturnsForAnyArgs(call =>
        {
            var updated = call.Arg<AccountSettings>();
            fixture.AccountList = [updated];
            return Task.FromResult(updated);
        });
        fixture.AddMessage(fixture.AccountList[0], "From the list", folderId: "Lists");
        return fixture;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_folder_of_a_message_is_excluded_after_a_confirmation(bool confirmed)
    {
        var fixture = Fixture();
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(confirmed);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([vm.Messages[0]]);
        Assert.True(vm.CanExcludeSelectedFolder);

        await vm.ExcludeSelectedFolderCommand.ExecuteAsync(null);

        Assert.Equal(confirmed ? ["Lists"] : [], fixture.AccountList[0].ExcludedFolders);
        await fixture.Sync.ReceivedWithAnyArgs(confirmed ? 1 : 0).ReloadAccountsAsync(Ct);
    }

    [Fact]
    public async Task A_message_of_the_inbox_offers_no_exclusion()
    {
        var fixture = Fixture();
        fixture.Messages.Clear();
        fixture.AddMessage(fixture.AccountList[0], "Inbox", folderId: MailMonitor.Application.Sync.SyncCoordinator.InboxScopeId);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([vm.Messages[0]]);

        Assert.False(vm.CanExcludeSelectedFolder);
    }

    [Fact]
    public async Task Grouping_by_folder_is_stored_for_the_account_and_applies_to_its_list_only()
    {
        var fixture = Fixture();
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        await node.ToggleGroupByFolderCommand.ExecuteAsync(null);

        Assert.True(fixture.AccountList[0].View.GroupByFolder);
        Assert.True(node.IsGroupedByFolder);
        vm.SelectedNode = node;
        Assert.True(vm.GroupByFolder);
        vm.SelectedNode = vm.Navigation[0];
        Assert.False(vm.GroupByFolder);
    }

    [Fact]
    public async Task All_accounts_has_its_own_grouping_that_is_remembered()
    {
        var fixture = Fixture();
        using (var vm = fixture.Create())
        {
            await vm.InitializeAsync(Ct);
            var all = Assert.IsType<AllAccountsNodeViewModel>(vm.Navigation[0]);
            Assert.False(vm.GroupByAccount || vm.GroupByFolder);

            all.ToggleGroupByAccountCommand!.Execute(null);
            all.ToggleGroupByFolderCommand!.Execute(null);

            Assert.True(vm.GroupByAccount && vm.GroupByFolder);
            Assert.True(all.IsGroupedByAccount && all.IsGroupedByFolder);
            vm.SelectedNode = vm.Navigation[1];
            Assert.False(vm.GroupByAccount || vm.GroupByFolder);
        }

        using var restarted = fixture.Create();
        await restarted.InitializeAsync(Ct);
        Assert.True(restarted.GroupByAccount && restarted.GroupByFolder);
        await restarted.LastReload;
        fixture.Providers.ReceivedWithAnyArgs().AcquireProvider(default!);
    }

    [Fact]
    public async Task Check_now_checks_one_account_and_is_off_for_a_disabled_one()
    {
        var fixture = Fixture();
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        fixture.Sync.ClearReceivedCalls();
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();

        await node.CheckNowCommand.ExecuteAsync(null);

        await fixture.Sync.Received(1).RefreshAsync(node.Settings.Id, Arg.Any<CancellationToken>());
        node.UpdateSettings(node.Settings with { IsEnabled = false });
        Assert.False(node.CheckNowCommand.CanExecute(null));
    }

    [Fact]
    public async Task Accounts_have_a_gap_and_a_band_in_their_colour_unless_colours_are_off()
    {
        var fixture = Fixture();
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        var color = Color.Parse("#1565C0");

        Assert.True(node.RowMargin.Top > 0);
        Assert.Equal(default, vm.Navigation[0].RowMargin);
        Assert.Equal(AccountColorBrushes.TintColor(color, darkTheme: false), ((ISolidColorBrush)node.RowBackground).Color);
        vm.IsDarkTheme = true;
        Assert.Equal(AccountColorBrushes.TintColor(color, darkTheme: true), ((ISolidColorBrush)node.RowBackground).Color);
        vm.AccountColorStyle = MessageListAccountColorStyle.None;
        Assert.Same(Brushes.Transparent, node.RowBackground);
    }
}
