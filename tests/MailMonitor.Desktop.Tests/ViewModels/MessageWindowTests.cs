using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

public sealed class MessageWindowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(MainViewModelFixture Fixture, MainWindowViewModel Vm, AccountSettings Account)> CreateAsync(
        MessageOpenMode mode,
        int messages = 3,
        AccessMode access = AccessMode.Manage)
    {
        var account = MainViewModelFixture.Account("Personal", access);
        var fixture = new MainViewModelFixture(account);
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { MessageOpenMode = mode } };
        for (var i = 0; i < messages; i++)
        {
            fixture.AddMessage(account, "Message " + i);
        }

        var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        return (fixture, vm, account);
    }

    private static MessageRowViewModel Select(MainWindowViewModel vm, int index)
    {
        var row = vm.Messages[index];
        vm.SetSelection([row]);
        return row;
    }

    [Fact]
    public async Task Open_mode_is_read_from_the_configuration_and_defaults_to_double_click()
    {
        var (_, vm, _) = await CreateAsync(MessageOpenMode.PreviewPaneOnly);
        using (vm)
        {
            Assert.Equal(MessageOpenMode.PreviewPaneOnly, vm.OpenMode);
        }

        var fixture = new MainViewModelFixture(MainViewModelFixture.Account("A"));
        using var defaults = fixture.Create();
        await defaults.InitializeAsync(Ct);
        Assert.Equal(MessageOpenMode.DoubleClickOpensWindow, defaults.OpenMode);
    }

    [Fact]
    public async Task Undefined_open_mode_in_the_configuration_falls_back_to_the_default()
    {
        var (_, vm, _) = await CreateAsync((MessageOpenMode)42);
        using (vm)
        {
            Assert.Equal(MessageOpenMode.DoubleClickOpensWindow, vm.OpenMode);
        }
    }

    [Fact]
    public async Task Double_click_mode_opens_on_double_click_and_enter_but_not_on_a_click()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var row = Select(vm, 0);

        Assert.False(vm.ActivateMessage(row, MessageActivation.Click));
        fixture.Navigator.DidNotReceiveWithAnyArgs().ShowMessageWindow(default!, default);

        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        fixture.Navigator.Received(1).ShowMessageWindow(Arg.Is<MessageWindowViewModel>(w => w.Key == row.Key), true);

        var second = Select(vm, 1);
        Assert.True(vm.ActivateMessage(second, MessageActivation.Keyboard));
        Assert.Equal(2, vm.MessageWindows.Count);
        Assert.Contains(vm.MessageWindows, w => w.Key == second.Key && w.Title == "Message 1");
    }

    [Fact]
    public async Task Single_click_mode_opens_without_focus_and_reuses_the_reading_window()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.SingleClickOpensWindow);
        using var _ = vm;
        var first = Select(vm, 0);

        Assert.True(vm.ActivateMessage(first, MessageActivation.Click));
        fixture.Navigator.Received(1).ShowMessageWindow(Arg.Any<MessageWindowViewModel>(), false);
        var window = Assert.Single(vm.MessageWindows);

        var second = Select(vm, 1);
        Assert.True(vm.ActivateMessage(second, MessageActivation.Click));

        Assert.Same(window, Assert.Single(vm.MessageWindows));
        Assert.Equal(second.Key, window.Key);
        fixture.Navigator.ReceivedWithAnyArgs(1).ShowMessageWindow(default!, default);

        var activations = 0;
        window.ActivationRequested += (_, _) => activations++;
        Assert.True(vm.ActivateMessage(second, MessageActivation.Keyboard));
        Assert.Equal(1, activations);
    }

    [Fact]
    public async Task Preview_pane_only_mode_never_opens_a_window_on_click_or_enter()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.PreviewPaneOnly);
        using var _ = vm;
        var row = Select(vm, 0);

        Assert.False(vm.ActivateMessage(row, MessageActivation.Click));
        Assert.False(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        Assert.False(vm.ActivateMessage(row, MessageActivation.Keyboard));
        fixture.Navigator.DidNotReceiveWithAnyArgs().ShowMessageWindow(default!, default);

        // The explicit menu command still opens a window.
        Assert.True(vm.OpenSelectedInWindowCommand.CanExecute(null));
        vm.OpenSelectedInWindowCommand.Execute(null);
        Assert.Single(vm.MessageWindows);
    }

    [Theory]
    [InlineData(MessageOpenMode.SingleClickOpensWindow)]
    [InlineData(MessageOpenMode.DoubleClickOpensWindow)]
    public async Task Modified_clicks_and_multi_selection_do_not_open_a_window(MessageOpenMode mode)
    {
        var (fixture, vm, _) = await CreateAsync(mode);
        using var _ = vm;
        var row = Select(vm, 0);

        Assert.False(vm.ActivateMessage(row, MessageActivation.ModifiedClick));

        vm.SetSelection([vm.Messages[0], vm.Messages[1]]);
        Assert.False(vm.ActivateMessage(row, MessageActivation.Click));
        Assert.False(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        Assert.False(vm.ActivateMessage(row, MessageActivation.Keyboard));
        Assert.False(vm.OpenSelectedInWindowCommand.CanExecute(null));

        fixture.Navigator.DidNotReceiveWithAnyArgs().ShowMessageWindow(default!, default);
        Assert.Empty(vm.MessageWindows);
    }

    [Fact]
    public async Task Opening_the_same_message_again_focuses_its_existing_window()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var row = Select(vm, 0);
        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        var window = Assert.Single(vm.MessageWindows);
        var activations = 0;
        window.ActivationRequested += (_, _) => activations++;

        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        vm.OpenSelectedInWindowCommand.Execute(null);

        Assert.Same(window, Assert.Single(vm.MessageWindows));
        Assert.Equal(2, activations);
        fixture.Navigator.ReceivedWithAnyArgs(1).ShowMessageWindow(default!, default);
    }

    [Fact]
    public async Task Opening_a_message_shows_the_safe_preview_and_marks_it_read_only_locally()
    {
        var (fixture, vm, account) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var provider = Substitute.For<IMailProvider>();
        provider.Capabilities.Returns(fixture.Capabilities);
        provider.DownloadRawMessageAsync(Arg.Any<MessageKey>(), Arg.Any<Stream>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var mime = "From: Sender <sender@example.test>\r\nSubject: Message 0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nHello from the window.\r\n";
                return call.Arg<Stream>().WriteAsync(Encoding.UTF8.GetBytes(mime)).AsTask();
            });
        fixture.Providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ => new MailProviderLease(provider));
        var row = Select(vm, 0);

        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        var window = Assert.Single(vm.MessageWindows);
        await window.CurrentLoad;

        Assert.Contains("Hello from the window.", window.Preview.Body, StringComparison.Ordinal);
        await vm.LastViewedMark;

        // The server is never changed by viewing unless the user enabled it (Settings > Reading).
        await provider.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
        await fixture.Cache.Received(1).SetLocalReadAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.Single() == row.Key), true, Arg.Any<CancellationToken>());
        Assert.True(row.IsRead);
        Assert.Equal(account.Id, window.Key.AccountId);
    }

    [Fact]
    public async Task Opening_a_message_with_mark_read_on_view_never_keeps_it_unread()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        vm.MarkReadOnView = MarkReadOnViewMode.Never;
        var row = Select(vm, 0);

        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        await vm.LastViewedMark;

        Assert.True(row.IsUnread);
        await fixture.Cache.DidNotReceiveWithAnyArgs().SetLocalReadAsync(default!, default, Ct);
    }

    [Fact]
    public async Task Opening_a_message_marks_it_read_on_the_server_only_when_enabled()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        vm.MarkReadOnServerOnView = true;
        var row = Select(vm, 0);

        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        await vm.LastViewedMark;

        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.MarkRead && r.Messages.Single() == row.Key),
            Arg.Any<CancellationToken>());
        Assert.True(row.IsRead);
    }

    [Fact]
    public async Task Window_commands_follow_the_same_capability_rules_as_the_main_window()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow, access: AccessMode.ReadOnly);
        using var _ = vm;
        var row = Select(vm, 0);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);

        // Mark read is kept locally for a read-only account; both windows explain that the same way.
        Assert.True(window.MarkReadCommand.CanExecute(null));
        Assert.False(window.ToggleFlagCommand.CanExecute(null));
        Assert.False(window.MoveToTrashCommand.CanExecute(null));
        Assert.Equal(vm.MarkReadToolTip, window.MarkReadToolTip);
        Assert.NotEqual(Strings.Tip_MarkRead, window.MarkReadToolTip);
        Assert.Equal(vm.FlagToolTip, window.FlagToolTip);
        Assert.Equal(vm.MarkReadCommand.CanExecute(null), window.MarkReadCommand.CanExecute(null));
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
    }

    [Fact]
    public async Task Window_commands_run_the_main_window_operations_for_its_message()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var row = Select(vm, 0);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);

        // The main selection moves on; the window still acts on its own message.
        Select(vm, 2);
        Assert.True(window.MarkReadCommand.CanExecute(null));
        await window.MarkReadCommand.ExecuteAsync(null);
        await window.ToggleFlagCommand.ExecuteAsync(null);

        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.MarkRead && r.Messages.Single() == row.Key),
            Arg.Any<CancellationToken>());
        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.Flag && r.Messages.Single() == row.Key),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Move_to_trash_from_the_window_uses_the_confirmation_of_the_main_window()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var row = Select(vm, 0);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(false));

        await window.MoveToTrashCommand.ExecuteAsync(null);

        await fixture.Dialogs.ReceivedWithAnyArgs(1).ConfirmAsync(default!, default!, default!, default);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
    }

    [Fact]
    public async Task Previous_and_next_walk_the_current_list_in_the_same_window()
    {
        var (_, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var first = Select(vm, 0);
        vm.ActivateMessage(first, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);

        Assert.False(window.PreviousCommand.CanExecute(null));
        Assert.True(window.NextCommand.CanExecute(null));
        window.NextCommand.Execute(null);
        Assert.Equal(vm.Messages[1].Key, window.Key);
        window.NextCommand.Execute(null);
        Assert.Equal(vm.Messages[2].Key, window.Key);
        Assert.False(window.NextCommand.CanExecute(null));
        window.PreviousCommand.Execute(null);
        Assert.Equal(vm.Messages[1].Key, window.Key);
        Assert.Same(window, Assert.Single(vm.MessageWindows));

        // Opening the message the window now shows focuses that window rather than opening another one.
        vm.SetSelection([vm.Messages[1]]);
        Assert.True(vm.ActivateMessage(vm.Messages[1], MessageActivation.DoubleClick));
        Assert.Single(vm.MessageWindows);
    }

    [Fact]
    public async Task Navigating_to_a_message_shown_in_another_window_focuses_that_window()
    {
        var (_, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        vm.ActivateMessage(Select(vm, 0), MessageActivation.DoubleClick);
        vm.ActivateMessage(Select(vm, 1), MessageActivation.DoubleClick);
        var firstWindow = vm.MessageWindows.Single(w => w.Key == vm.Messages[0].Key);
        var secondWindow = vm.MessageWindows.Single(w => w.Key == vm.Messages[1].Key);
        var activations = 0;
        secondWindow.ActivationRequested += (_, _) => activations++;

        firstWindow.NextCommand.Execute(null);

        Assert.Equal(1, activations);
        Assert.Equal(vm.Messages[0].Key, firstWindow.Key);
    }

    [Fact]
    public async Task Removing_the_account_closes_its_message_windows_but_keeps_those_of_other_accounts()
    {
        var (fixture, vm, account) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var other = MainViewModelFixture.Account("Work");
        fixture.AddMessage(other, "Other account message");
        fixture.AccountList = [account, other];
        fixture.Accounts.AccountsChanged += NSubstitute.Raise.Event();
        await WaitForAsync(() => vm.Navigation.Count == 3 && vm.Messages.Any(m => m.Key.AccountId == other.Id));

        var removedRow = vm.Messages.First(m => m.Key.AccountId == account.Id);
        var keptRow = vm.Messages.First(m => m.Key.AccountId == other.Id);
        Assert.True(vm.OpenMessageWindow(removedRow, reuseReadingWindow: false, activate: false));
        Assert.True(vm.OpenMessageWindow(keptRow, reuseReadingWindow: false, activate: false));
        var removedWindow = vm.MessageWindows.Single(w => w.Key == removedRow.Key);
        var keptWindow = vm.MessageWindows.Single(w => w.Key == keptRow.Key);
        var closeRequests = 0;
        removedWindow.CloseRequested += (_, _) => closeRequests++;
        keptWindow.CloseRequested += (_, _) => throw new InvalidOperationException("The other account's window must stay open.");

        fixture.AccountList = [other];
        fixture.Accounts.AccountsChanged += NSubstitute.Raise.Event();
        await WaitForAsync(() => vm.Navigation.Count == 2);

        Assert.Equal(1, closeRequests);
        Assert.False(removedWindow.IsOpen);
        Assert.True(keptWindow.IsOpen);
        Assert.Same(keptWindow, Assert.Single(vm.MessageWindows));
    }

    [Fact]
    public async Task Closing_a_window_forgets_it_and_remembers_the_placement_globally()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var row = Select(vm, 0);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);
        var closeRequests = 0;
        window.CloseRequested += (_, _) => closeRequests++;
        var placement = new WindowPlacement { X = 40, Y = 50, Width = 900, Height = 700 };

        window.CloseCommand.Execute(null);
        Assert.Equal(1, closeRequests);
        window.OnClosed(placement);
        window.OnClosed(placement);

        Assert.Empty(vm.MessageWindows);
        Assert.False(window.IsOpen);
        Assert.Equal(placement, vm.MessageWindowPlacement);
        await WaitForAsync(() => fixture.ConfigurationStore.Current.Ui.MessageWindow == placement);
        Assert.Equal(1, fixture.ConfigurationStore.SaveCount);

        // Opening it again creates a new window.
        Assert.True(vm.ActivateMessage(row, MessageActivation.DoubleClick));
        Assert.NotSame(window, Assert.Single(vm.MessageWindows));
    }

    [Fact]
    public async Task Saved_placement_is_kept_when_the_main_window_layout_is_saved()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        var placement = new WindowPlacement { X = 1, Y = 2, Width = 800, Height = 600, Maximized = true };
        fixture.ConfigurationStore.Current = fixture.ConfigurationStore.Current with
        {
            Ui = fixture.ConfigurationStore.Current.Ui with { MessageWindow = placement },
        };

        await vm.SaveUiPreferencesAsync(new UiPreferences { WindowWidth = 1000 }, Ct);

        Assert.Equal(placement, fixture.ConfigurationStore.Current.Ui.MessageWindow);
    }

    [Fact]
    public async Task Failure_to_show_a_window_is_reported_and_not_remembered()
    {
        var (fixture, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow);
        using var _ = vm;
        fixture.Navigator.When(n => n.ShowMessageWindow(Arg.Any<MessageWindowViewModel>(), Arg.Any<bool>()))
            .Do(_ => throw new InvalidOperationException("platform"));
        var row = Select(vm, 0);

        Assert.False(vm.ActivateMessage(row, MessageActivation.DoubleClick));

        Assert.Empty(vm.MessageWindows);
        Assert.Equal(Strings.Notify_WindowFailed, vm.StatusMessage);
    }

    [Fact]
    public async Task The_number_of_open_windows_is_bounded()
    {
        var (_, vm, _) = await CreateAsync(MessageOpenMode.DoubleClickOpensWindow, messages: MainWindowViewModel.MaxMessageWindows + 1);
        using var _ = vm;
        for (var i = 0; i < MainWindowViewModel.MaxMessageWindows; i++)
        {
            Assert.True(vm.ActivateMessage(Select(vm, i), MessageActivation.DoubleClick));
        }

        Assert.False(vm.ActivateMessage(Select(vm, MainWindowViewModel.MaxMessageWindows), MessageActivation.DoubleClick));
        Assert.Equal(MainWindowViewModel.MaxMessageWindows, vm.MessageWindows.Count);
        Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !Holds(); i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(Holds());

        // The immediate test dispatcher replaces the rows on a pool thread; a condition that enumerates them meanwhile is
        // not met yet.
        bool Holds()
        {
            try
            {
                return condition();
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
