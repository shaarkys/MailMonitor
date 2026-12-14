using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Local read state, the "new" state and the counts that feed the tray.</summary>
public sealed class ReadStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(MainViewModelFixture Fixture, MainWindowViewModel Vm)> CreateAsync(
        GeneralSettings? general = null, Action<MainViewModelFixture, AccountSettings>? addMessages = null)
    {
        var account = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(account);
        fixture.ConfigurationStore.Current = new AppConfiguration { Accounts = [account], General = general ?? new GeneralSettings() };
        if (addMessages is null)
        {
            fixture.AddMessage(account, "First");
            fixture.AddMessage(account, "Second");
        }
        else
        {
            addMessages(fixture, account);
        }

        var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        return (fixture, vm);
    }

    private static async Task<MessageRowViewModel> SelectAsync(MainWindowViewModel vm, int index)
    {
        var row = vm.Messages[index];
        vm.SetSelection([row]);
        await Task.Yield();
        return row;
    }

    [Fact]
    public async Task Preview_marks_the_message_read_locally_after_it_stayed_selected()
    {
        var (fixture, vm) = await CreateAsync();
        using var _ = vm;
        var row = await SelectAsync(vm, 0);

        fixture.Time.Advance(MainWindowViewModel.MarkReadOnViewDelay - TimeSpan.FromMilliseconds(1));
        Assert.True(row.IsUnread);

        fixture.Time.Advance(TimeSpan.FromMilliseconds(1));
        await vm.PendingMarkReadRun;
        await vm.LastViewedMark;

        Assert.True(row.IsRead);
        await fixture.Cache.Received(1).SetLocalReadAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.Single() == row.Key), true, Arg.Any<CancellationToken>());
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
    }

    [Fact]
    public async Task Changing_the_selection_before_the_delay_cancels_the_mark()
    {
        var (fixture, vm) = await CreateAsync();
        using var _ = vm;
        var first = await SelectAsync(vm, 0);
        fixture.Time.Advance(TimeSpan.FromMilliseconds(1000));

        var second = await SelectAsync(vm, 1);
        fixture.Time.Advance(TimeSpan.FromMilliseconds(1000));
        await vm.LastViewedMark;

        Assert.True(first.IsUnread);
        Assert.True(second.IsUnread);
        await fixture.Cache.DidNotReceiveWithAnyArgs().SetLocalReadAsync(default!, default, Ct);

        fixture.Time.Advance(TimeSpan.FromMilliseconds(500));
        await vm.PendingMarkReadRun;
        await vm.LastViewedMark;
        Assert.True(second.IsRead);
        Assert.True(first.IsUnread);
    }

    [Theory]
    [InlineData(MarkReadOnViewMode.MessageWindow)]
    [InlineData(MarkReadOnViewMode.Never)]
    public async Task Preview_does_not_mark_read_unless_the_setting_includes_it(MarkReadOnViewMode mode)
    {
        var (fixture, vm) = await CreateAsync(new GeneralSettings { MarkReadOnView = mode });
        using var _ = vm;
        Assert.Equal(mode, vm.MarkReadOnView);
        var row = await SelectAsync(vm, 0);

        fixture.Time.Advance(MainWindowViewModel.MarkReadOnViewDelay * 2);
        await vm.PendingMarkReadRun;
        await vm.LastViewedMark;

        Assert.True(row.IsUnread);
        await fixture.Cache.DidNotReceiveWithAnyArgs().SetLocalReadAsync(default!, default, Ct);
    }

    [Fact]
    public async Task Preview_with_the_server_option_also_marks_the_message_read_on_the_server()
    {
        var (fixture, vm) = await CreateAsync(new GeneralSettings { MarkReadOnServerOnView = true });
        using var _ = vm;
        var row = await SelectAsync(vm, 0);

        fixture.Time.Advance(MainWindowViewModel.MarkReadOnViewDelay);
        await vm.PendingMarkReadRun;
        await vm.LastViewedMark;

        Assert.True(row.IsRead);
        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.MarkRead && r.Messages.Single() == row.Key),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_server_option_never_reaches_a_read_only_account()
    {
        var (fixture, vm) = await CreateAsync(new GeneralSettings { MarkReadOnServerOnView = true });
        using var _ = vm;
        fixture.AccountList = [fixture.AccountList[0] with { AccessMode = AccessMode.ReadOnly }];
        fixture.Accounts.AccountsChanged += Raise.Event();
        await WaitUntilAsync(() => vm.MarkReadToolTip != Strings.Tip_MarkRead);
        await vm.LastReload;
        var row = await SelectAsync(vm, 0);

        fixture.Time.Advance(MainWindowViewModel.MarkReadOnViewDelay);
        await vm.PendingMarkReadRun;
        await vm.LastViewedMark;

        Assert.True(row.IsRead);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
    }

    [Fact]
    public async Task New_and_unread_totals_feed_the_tray_and_new_rows_are_distinct()
    {
        var (_, vm) = await CreateAsync(addMessages: (fixture, account) =>
        {
            fixture.AddMessage(account, "Brand new", isNew: true);
            fixture.AddMessage(account, "Unread");
            fixture.AddMessage(account, "Read", isRead: true);
            fixture.AddMessage(account, "Pop unknown", isRead: null);
        });
        using var _ = vm;

        Assert.Equal(1, vm.TotalNew);
        Assert.Equal(3, vm.TotalUnread);
        var counts = Assert.Single(vm.AccountCounts);
        Assert.Equal(new AccountMailCount("Work", 1, 3), counts);

        var rows = vm.Messages.ToDictionary(r => r.Subject);
        Assert.True(rows["Brand new"].IsNew);
        Assert.False(rows["Brand new"].IsUnreadNotNew);
        Assert.Equal(Strings.Read_New, rows["Brand new"].ReadToolTip);
        Assert.True(rows["Unread"].IsUnreadNotNew);
        Assert.True(rows["Pop unknown"].IsUnread);
        Assert.False(rows["Read"].IsUnread);
        Assert.True(rows["Brand new"].ReadSortKey < rows["Unread"].ReadSortKey);
        Assert.True(rows["Unread"].ReadSortKey < rows["Read"].ReadSortKey);
    }

    [Fact]
    public async Task Activating_the_window_acknowledges_new_mail_after_a_delay()
    {
        var (fixture, vm) = await CreateAsync(addMessages: (fixture, account) => fixture.AddMessage(account, "Brand new", isNew: true));
        using var _ = vm;
        Assert.Equal(1, vm.TotalNew);

        vm.SetWindowActive(true);
        fixture.Time.Advance(MainWindowViewModel.AcknowledgeNewDelay - TimeSpan.FromMilliseconds(1));
        await fixture.Cache.DidNotReceiveWithAnyArgs().ClearAllNewAsync(Ct);

        // Switching away before the delay keeps the mail new.
        vm.SetWindowActive(false);
        fixture.Time.Advance(MainWindowViewModel.AcknowledgeNewDelay);
        await fixture.Cache.DidNotReceiveWithAnyArgs().ClearAllNewAsync(Ct);

        vm.SetWindowActive(true);
        fixture.Time.Advance(MainWindowViewModel.AcknowledgeNewDelay);
        await vm.PendingAcknowledgeRun;
        await WaitUntilAsync(() => vm.TotalNew == 0);

        await fixture.Cache.Received(1).ClearAllNewAsync(Arg.Any<CancellationToken>());
        Assert.False(vm.Messages.Single().IsNew);
        Assert.True(vm.Messages.Single().IsUnread);
        Assert.Equal(1, vm.TotalUnread);
    }

    [Fact]
    public async Task Window_active_before_the_first_count_load_still_acknowledges_new_mail()
    {
        var account = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(account);
        fixture.ConfigurationStore.Current = new AppConfiguration { Accounts = [account], General = new GeneralSettings() };
        fixture.AddMessage(account, "Kept from last session", isNew: true);
        using var vm = fixture.Create();

        // At startup the window is activated before the counts are loaded.
        vm.SetWindowActive(true);
        Assert.Equal(0, vm.TotalNew);
        await vm.InitializeAsync(Ct);
        await WaitUntilAsync(() => vm.TotalNew == 1);

        fixture.Time.Advance(MainWindowViewModel.AcknowledgeNewDelay);
        await vm.PendingAcknowledgeRun;
        await WaitUntilAsync(() => vm.TotalNew == 0);

        await fixture.Cache.Received(1).ClearAllNewAsync(Arg.Any<CancellationToken>());
        Assert.Equal(1, vm.TotalUnread);
    }

    [Fact]
    public async Task Mark_all_as_seen_clears_new_but_keeps_unread()
    {
        var (fixture, vm) = await CreateAsync(addMessages: (fixture, account) =>
        {
            fixture.AddMessage(account, "One", isNew: true);
            fixture.AddMessage(account, "Two", isNew: true);
        });
        using var _ = vm;
        Assert.Equal(2, vm.TotalNew);

        await vm.MarkAllSeenCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.TotalNew == 0);

        Assert.All(vm.Messages, r => Assert.False(r.IsNew));
        Assert.Equal(2, vm.TotalUnread);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
    }

    [Fact]
    public async Task Reading_settings_are_applied_when_the_general_settings_are_saved()
    {
        var (fixture, vm) = await CreateAsync();
        using var _ = vm;
        Assert.Equal(MarkReadOnViewMode.PreviewAndWindow, vm.MarkReadOnView);
        Assert.False(vm.MarkReadOnServerOnView);
        Assert.Equal(TrayCountMode.New, vm.TrayCountMode);

        await fixture.Configuration.UpdateGeneralAsync(
            g => g with
            {
                MarkReadOnView = MarkReadOnViewMode.Never,
                MarkReadOnServerOnView = true,
                TrayCountMode = TrayCountMode.NewAndUnread,
            },
            Ct);
        await WaitUntilAsync(() => vm.TrayCountMode == TrayCountMode.NewAndUnread);

        Assert.Equal(MarkReadOnViewMode.Never, vm.MarkReadOnView);
        Assert.True(vm.MarkReadOnServerOnView);
        Assert.Equal(TrayCountMode.NewAndUnread, vm.TrayCountMode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(condition());
    }
}
