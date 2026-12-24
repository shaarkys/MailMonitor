using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>A click in the new-mail popup selects the message in the main window's list.</summary>
public sealed class RevealMessageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccountSettings _home = MainViewModelFixture.Account("Home");
    private readonly AccountSettings _work = MainViewModelFixture.Account("Work");

    [AvaloniaFact]
    public async Task The_current_view_stays_when_it_lists_every_announced_message()
    {
        var (fixture, main, window) = await OpenAsync();
        main.SelectedNode = Node(main, _home);
        await main.LastReload;
        var first = Arrive(fixture, _home, "First");
        var second = Arrive(fixture, _home, "Second");

        Assert.True(await main.RevealMessageAsync(second, [first, second], Ct));
        Dispatcher.UIThread.RunJobs();

        Assert.Same(Node(main, _home), main.SelectedNode);
        Assert.Equal(second, Assert.Single(main.Selection).Key);
        Assert.Contains(main.Messages, r => r.Key == first);
        fixture.Navigator.DidNotReceiveWithAnyArgs().ShowMessageWindow(default!, default);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Mail_of_two_accounts_is_listed_in_All_accounts()
    {
        var (fixture, main, window) = await OpenAsync();
        main.SelectedNode = Node(main, _home);
        await main.LastReload;
        var home = Arrive(fixture, _home, "First");
        var work = Arrive(fixture, _work, "Second");

        Assert.True(await main.RevealMessageAsync(home, [home, work], Ct));
        Dispatcher.UIThread.RunJobs();

        Assert.IsType<AllAccountsNodeViewModel>(main.SelectedNode);
        Assert.Equal(home, Assert.Single(main.Selection).Key);
        Assert.Contains(main.Messages, r => r.Key == work);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Unread_only_is_switched_off_only_when_it_hides_the_message()
    {
        var (fixture, main, window) = await OpenAsync();
        main.UnreadOnly = true;
        await main.LastReload;
        var key = Arrive(fixture, _home, "First");

        Assert.True(await main.RevealMessageAsync(key, [key], Ct));
        Assert.True(main.UnreadOnly);

        await fixture.Cache.SetLocalReadAsync([key], true, Ct); // read elsewhere before the click
        fixture.Cache.GetAsync(key, Arg.Any<CancellationToken>()).Returns(fixture.Messages.Single(m => m.Summary.Key == key));
        Assert.True(await main.RevealMessageAsync(key, [key], Ct));
        Assert.False(main.UnreadOnly);
        Assert.Equal(key, Assert.Single(main.Selection).Key);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_message_that_the_list_cannot_show_opens_in_a_window_and_a_deleted_one_does_nothing()
    {
        var flaggedOnly = _home with { View = new AccountViewSettings { FlaggedOnly = true } };
        var (fixture, main, window) = await OpenAsync(flaggedOnly);
        fixture.Navigator.ClearReceivedCalls();
        var key = Arrive(fixture, flaggedOnly, "Hidden");

        Assert.True(await main.RevealMessageAsync(key, [key], Ct));
        fixture.Navigator.Received(1).ShowMessageWindow(Arg.Is<MessageWindowViewModel>(w => w.Title == "Hidden"), true);

        Assert.False(await main.RevealMessageAsync(new MessageKey(_work.Id, "gone"), [], Ct));
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_message_is_scrolled_into_view_even_in_a_collapsed_group(bool collapsed)
    {
        var (fixture, main, window) = await OpenAsync();
        for (var i = 0; i < 200; i++)
        {
            fixture.AddMessage(_home, "Old " + i);
        }

        var key = Arrive(fixture, _work, "Last");
        if (collapsed)
        {
            await main.ToggleGroupAllByAccountCommand.ExecuteAsync(null);
        }

        Assert.True(await main.RevealMessageAsync(key, [key], Ct));
        Dispatcher.UIThread.RunJobs();
        var grid = window.FindControl<DataGrid>("MessageGrid")!;
        if (collapsed)
        {
            // As a user does it: collapse the visible group of the message, then scroll away.
            grid.CollapseRowGroup(grid.GetGroupFromItem(main.Selection[0], 0)!, true);
            Dispatcher.UIThread.RunJobs();
            grid.ScrollIntoView(main.Messages[0], null);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(VisibleKeys(grid), k => k == key);
            Assert.True(await main.RevealMessageAsync(key, [key], Ct));
            Dispatcher.UIThread.RunJobs();
        }

        Assert.Contains(VisibleKeys(grid), k => k == key);
        Assert.Equal(key, Assert.Single(main.Selection).Key);
        window.Close();
    }

    private static IEnumerable<MessageKey> VisibleKeys(DataGrid grid) =>
        grid.GetVisualDescendants().OfType<DataGridRow>()
            .Where(r => r.IsVisible).Select(r => r.DataContext).OfType<MessageRowViewModel>().Select(r => r.Key);

    private static AccountNodeViewModel Node(MainWindowViewModel main, AccountSettings account) =>
        main.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == account.Id);

    /// <summary>A message the cache has, but the list does not show yet.</summary>
    private static MessageKey Arrive(MainViewModelFixture fixture, AccountSettings account, string subject)
    {
        var message = fixture.AddMessage(account, subject, isNew: true);
        fixture.Cache.GetAsync(message.Summary.Key, Arg.Any<CancellationToken>()).Returns(message);
        return message.Summary.Key;
    }

    private async Task<(MainViewModelFixture Fixture, MainWindowViewModel Main, MainWindow Window)> OpenAsync(AccountSettings? home = null)
    {
        var fixture = new MainViewModelFixture(home ?? _home, _work) { Dispatcher = new AvaloniaUiDispatcher() };
        var main = fixture.Create();
        await main.InitializeAsync(Ct);
        var window = new MainWindow { Width = 1200, Height = 700 };
        window.Attach(main, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (fixture, main, window);
    }
}
