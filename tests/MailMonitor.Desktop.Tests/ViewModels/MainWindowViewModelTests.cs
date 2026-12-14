using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

public sealed class MainWindowViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Initialize_loads_accounts_and_messages()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "Hello");
        fixture.AddMessage(work, "Report");
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.Equal(3, vm.Navigation.Count);
        Assert.IsType<AllAccountsNodeViewModel>(vm.Navigation[0]);
        Assert.Equal(2, vm.Messages.Count);
        Assert.False(vm.HasNoAccounts);
        Assert.True(vm.TotalUnread > 0);
        Assert.Equal(vm.TotalUnread, vm.Navigation.OfType<AccountNodeViewModel>().Sum(n => n.UnreadCount));
    }

    [Fact]
    public async Task Without_accounts_the_empty_state_is_shown()
    {
        var fixture = new MainViewModelFixture();
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.True(vm.HasNoAccounts);
        Assert.Empty(vm.Messages);
    }

    [Fact]
    public async Task Selecting_an_account_filters_the_query_by_that_account()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "Hello");
        fixture.AddMessage(work, "Report");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == work.Id);
        await vm.LastReload;

        var row = Assert.Single(vm.Messages);
        Assert.Equal("Report", row.Subject);
    }

    [Fact]
    public async Task Selecting_a_placeholder_node_keeps_the_previous_selection()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var accountNode = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        vm.SelectedNode = accountNode;

        vm.SelectedNode = accountNode.Children.OfType<PlaceholderNodeViewModel>().Single();

        Assert.Same(accountNode, vm.SelectedNode);
    }

    [Fact]
    public async Task Operations_are_split_into_one_request_per_account()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(work, "B");
        fixture.AddMessage(personal, "C");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.MarkReadCommand.ExecuteAsync(null);

        var requests = fixture.Operations.ReceivedCalls()
            .Select(c => (MessageOperationRequest)c.GetArguments()[0]!)
            .ToList();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.All(r.Messages, k => Assert.Equal(r.AccountId, k.AccountId)));
        Assert.Equal(2, requests.Single(r => r.AccountId == personal.Id).Messages.Count);
        Assert.Single(requests.Single(r => r.AccountId == work.Id).Messages);
        Assert.All(requests, r => Assert.Equal(MessageOperationKind.MarkRead, r.Kind));
        Assert.Equal(2, requests.Select(r => r.OperationId).Distinct().Count());
    }

    [Fact]
    public async Task Commands_are_disabled_with_an_explanation_for_read_only_accounts()
    {
        var readOnly = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(readOnly);
        fixture.AddMessage(readOnly, "Old");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);

        // Mark read stays available: it is kept in this application and the tooltip says so.
        Assert.True(vm.MarkReadCommand.CanExecute(null));
        Assert.Contains("Archive", vm.MarkReadToolTip, StringComparison.Ordinal);
        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        Assert.False(vm.ToggleFlagCommand.CanExecute(null));
        Assert.Contains("Archive", vm.MoveToTrashToolTip, StringComparison.Ordinal);
        Assert.True(vm.CopySubjectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Mixed_selection_with_a_read_only_account_is_rejected()
    {
        var manage = MainViewModelFixture.Account("Personal");
        var readOnly = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(manage, readOnly);
        fixture.AddMessage(manage, "A");
        fixture.AddMessage(readOnly, "B");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);
        await vm.ExecuteOperationAsync(MessageOperationKind.MoveToTrash, vm.Selection);

        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Mark_read_of_a_mixed_selection_goes_to_the_server_only_for_the_manage_account()
    {
        var manage = MainViewModelFixture.Account("Personal");
        var readOnly = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(manage, readOnly);
        var a = fixture.AddMessage(manage, "A");
        var b = fixture.AddMessage(readOnly, "B");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);
        await vm.ExecuteOperationAsync(MessageOperationKind.MarkRead, vm.Selection);

        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.AccountId == manage.Id && r.Messages.SequenceEqual(new[] { a.Summary.Key })),
            Arg.Any<CancellationToken>());
        await fixture.Operations.DidNotReceive().ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.AccountId == readOnly.Id), Arg.Any<CancellationToken>());
        await fixture.Cache.Received(1).SetLocalReadAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.SequenceEqual(new[] { b.Summary.Key })), true, Arg.Any<CancellationToken>());
        Assert.All(vm.Messages, row => Assert.True(row.IsRead));
        fixture.Notifier.DidNotReceiveWithAnyArgs().ShowError(default!, default!);
    }

    [Fact]
    public async Task Commands_are_disabled_when_the_provider_lacks_the_capability()
    {
        var account = MainViewModelFixture.Account("Limited");
        var fixture = new MainViewModelFixture(account)
        {
            Capabilities = ProviderCapabilities.MarkReadUnread | ProviderCapabilities.ServerReadState,
        };
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);

        Assert.True(vm.MarkReadCommand.CanExecute(null));
        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        Assert.False(vm.ToggleFlagCommand.CanExecute(null));
        Assert.False(vm.SaveAsEmlCommand.CanExecute(null));
        Assert.Contains("Limited", vm.FlagToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_are_disabled_without_selection()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([]);

        Assert.False(vm.MarkReadCommand.CanExecute(null));
        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        Assert.False(vm.CopySenderCommand.CanExecute(null));
        Assert.False(vm.ViewHeadersCommand.CanExecute(null));
    }

    [Fact]
    public async Task Move_to_trash_does_nothing_when_the_confirmation_is_declined()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.MoveToTrashCommand.ExecuteAsync(null);

        await fixture.Dialogs.ReceivedWithAnyArgs(1).ConfirmAsync(default!, default!, default!, default);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, TestContext.Current.CancellationToken);
        Assert.Single(vm.Messages);
    }

    [Fact]
    public async Task Move_to_trash_asks_once_names_the_accounts_and_runs_after_confirmation()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(work, "B");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.MoveToTrashCommand.ExecuteAsync(null);

        await fixture.Dialogs.Received(1).ConfirmAsync(
            Arg.Any<string>(),
            Arg.Is<string>(m => m.Contains("Personal", StringComparison.Ordinal) && m.Contains("Work", StringComparison.Ordinal)),
            Arg.Any<string>(),
            true);
        await fixture.Operations.Received(2).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.MoveToTrash),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_operations_are_shown_and_messages_are_not_removed()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        fixture.Operations.Configure().ExecuteAsync(default!, TestContext.Current.CancellationToken).ThrowsAsyncForAnyArgs(new InvalidOperationException("boom"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages.Single();
        vm.SetSelection([row]);

        await vm.MarkReadCommand.ExecuteAsync(null);

        Assert.Equal(OperationState.Failed, row.OperationState);
        Assert.True(row.IsOperationFailed);
        Assert.Single(vm.Messages);
        fixture.Notifier.ReceivedWithAnyArgs(1).ShowError(default!, default!);
        Assert.True(vm.HasStatusMessage);
    }

    [Fact]
    public async Task Missing_outcomes_are_reported_as_ambiguous()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        fixture.Operations.Configure().ExecuteAsync(default!, TestContext.Current.CancellationToken)
            .ReturnsForAnyArgs(call => Task.FromResult(new MessageOperationResult(call.Arg<MessageOperationRequest>().OperationId, [])));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages.Single();
        vm.SetSelection([row]);

        await vm.MarkReadCommand.ExecuteAsync(null);

        Assert.Equal(OperationState.Ambiguous, row.OperationState);
    }

    [Fact]
    public async Task Toggle_flag_unflags_when_every_selected_message_is_flagged()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A", isFlagged: true);
        fixture.AddMessage(account, "B", isFlagged: true);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.ToggleFlagCommand.ExecuteAsync(null);

        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.Unflag), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Toggle_flag_flags_when_any_selected_message_is_not_flagged()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A", isFlagged: true);
        fixture.AddMessage(account, "B", isFlagged: null);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.ToggleFlagCommand.ExecuteAsync(null);

        await fixture.Operations.Received(1).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.Flag), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Search_is_debounced_until_typing_pauses()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        fixture.Cache.ClearReceivedCalls();

        vm.SearchText = "i";
        fixture.Time.Advance(TimeSpan.FromMilliseconds(100));
        vm.SearchText = "in";
        fixture.Time.Advance(TimeSpan.FromMilliseconds(100));
        vm.SearchText = "inv";
        fixture.Time.Advance(MainWindowViewModel.SearchDebounce - TimeSpan.FromMilliseconds(1));

        await fixture.Cache.DidNotReceiveWithAnyArgs().QueryAsync(default!, TestContext.Current.CancellationToken);

        fixture.Time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntilAsync(() => fixture.Cache.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMailboxCache.QueryAsync)));

        await fixture.Cache.Received(1).QueryAsync(Arg.Is<MessageQuery>(q => q.SearchText == "inv"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Search_text_is_trimmed_and_limited()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        fixture.Cache.ClearReceivedCalls();

        vm.SearchText = "  " + new string('x', 500) + "  ";
        fixture.Time.Advance(MainWindowViewModel.SearchDebounce);
        await WaitUntilAsync(() => fixture.Cache.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMailboxCache.QueryAsync)));

        await fixture.Cache.Received(1).QueryAsync(
            Arg.Is<MessageQuery>(q => q.SearchText!.Length == MainWindowViewModel.MaxSearchLength && q.SearchText[0] == 'x'),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unread_only_reloads_immediately_with_the_filter()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        fixture.Cache.ClearReceivedCalls();

        vm.UnreadOnly = true;
        await vm.LastReload;

        await fixture.Cache.Received(1).QueryAsync(
            Arg.Is<MessageQuery>(q => q.UnreadOnly && q.Accounts.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Copy_sender_puts_distinct_addresses_on_the_clipboard()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        fixture.AddMessage(account, "B");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.CopySenderCommand.ExecuteAsync(null);

        await fixture.Clipboard.Received(1).SetTextAsync("sender@example.test");
    }

    [Fact]
    public async Task Secret_store_unavailability_shows_a_dismissible_banner()
    {
        var fixture = new MainViewModelFixture();
        fixture.SecretStore.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new MailMonitor.Core.Security.SecretStoreStatus(MailMonitor.Core.Security.SecretStoreAvailability.Unavailable, "keyring", "no daemon")));
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.True(vm.HasSecretStoreWarning);
        Assert.Contains("keyring", vm.SecretStoreWarning, StringComparison.Ordinal);
        vm.DismissSecretStoreWarningCommand.Execute(null);
        Assert.False(vm.HasSecretStoreWarning);
    }

    [Fact]
    public async Task Status_changes_update_the_account_node_and_error_summary()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        fixture.Sync.StatusChanged += Raise.EventWith(fixture.Sync, new MailMonitor.Application.Abstractions.AccountStatusChangedEventArgs
        {
            Status = new AccountRuntimeStatus { AccountId = account.Id, State = AccountConnectionState.Error, LastError = "Network: timeout" },
        });

        var node = vm.Navigation.OfType<AccountNodeViewModel>().Single();
        Assert.True(node.IsError);
        Assert.True(vm.HasAccountErrors);
        // The localized category is shown; the untranslated provider detail and enum name are not.
        Assert.Contains(MailMonitor.Desktop.Resources.Strings.Error_Category_Network, node.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("timeout", node.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("Network:", node.AutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sorting_by_a_cache_column_reloads_the_query_in_that_order()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSort("Size", descending: false);
        await vm.LastReload;
        var sized = fixture.Cache.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IMailboxCache.QueryAsync))
            .Select(c => (MessageQuery)c.GetArguments()[0]!)
            .Last();

        vm.SetSort("Read", descending: false);
        await vm.LastReload;
        var unmapped = fixture.Cache.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IMailboxCache.QueryAsync))
            .Select(c => (MessageQuery)c.GetArguments()[0]!)
            .Last();

        Assert.Equal(MessageSortField.Size, sized.SortBy);
        Assert.False(sized.Descending);
        Assert.Equal(MainWindowViewModel.MaxListedMessages, sized.Limit);
        Assert.Equal(MessageSortField.ReceivedUtc, unmapped.SortBy);
        Assert.True(unmapped.Descending);
    }

    [Theory]
    [InlineData("Received", MessageSortField.ReceivedUtc)]
    [InlineData("Subject", MessageSortField.Subject)]
    [InlineData("SenderAddress", MessageSortField.Sender)]
    [InlineData("Size", MessageSortField.Size)]
    public void Cache_sortable_columns_map_to_sort_fields(string columnId, MessageSortField expected) =>
        Assert.Equal(expected, MainWindowViewModel.SortFieldForColumn(columnId));

    [Theory]
    [InlineData("Read")]
    [InlineData("Sender")]
    [InlineData("Account")]
    [InlineData(null)]
    public void Other_columns_have_no_cache_sort_field(string? columnId) =>
        Assert.Null(MainWindowViewModel.SortFieldForColumn(columnId));

    [Fact]
    public async Task Pause_toggles_the_coordinator_and_state_text()
    {
        var fixture = new MainViewModelFixture();
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        fixture.Sync.IsPaused.Returns(false, true);

        vm.TogglePauseCommand.Execute(null);

        fixture.Sync.Received(1).Pause();
        Assert.True(vm.IsPaused);
    }

    [Fact]
    public async Task Removed_accounts_disappear_from_navigation_after_accounts_changed()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == work.Id);
        await vm.LastReload;

        fixture.AccountList = [personal];
        fixture.Accounts.AccountsChanged += Raise.Event();
        await WaitUntilAsync(() => vm.Navigation.Count == 2);

        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedNode);
    }

    [Fact]
    public async Task Overlapping_account_reloads_are_serialized_and_do_not_duplicate_nodes()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var home = MainViewModelFixture.Account("Home");
        var fixture = new MainViewModelFixture(personal);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        // Status lookups for the new accounts block until released, so the first reload is still running when the
        // next AccountsChanged events arrive.
        var statusGate = new TaskCompletionSource<AccountRuntimeStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Cache.GetStatusAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>()).Returns(_ => statusGate.Task);
        fixture.AccountList = [personal, work, home];
        fixture.Accounts.ClearReceivedCalls();

        fixture.Accounts.AccountsChanged += Raise.Event();
        await WaitUntilAsync(() => fixture.Cache.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IMailboxCache.GetStatusAsync)));
        fixture.Accounts.AccountsChanged += Raise.Event();
        fixture.Accounts.AccountsChanged += Raise.Event();
        statusGate.SetResult(null);

        await WaitUntilAsync(() => vm.Navigation.Count == 4
            && fixture.Accounts.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAccountService.GetAccountsAsync)) == 2);

        var ids = vm.Navigation.OfType<AccountNodeViewModel>().Select(n => n.Settings.Id).ToList();
        Assert.Equal([personal.Id, work.Id, home.Id], ids);
        // The third event was coalesced into the reload that was still waiting for the first one.
        Assert.Equal(2, fixture.Accounts.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAccountService.GetAccountsAsync)));

        // A later reload still works (duplicate nodes used to make ToDictionary throw here).
        fixture.AccountList = [home, personal];
        fixture.Accounts.AccountsChanged += Raise.Event();
        await WaitUntilAsync(() => vm.Navigation.Count == 3);
        Assert.Equal([home.Id, personal.Id], vm.Navigation.OfType<AccountNodeViewModel>().Select(n => n.Settings.Id));
        Assert.NotEqual(MailMonitor.Desktop.Resources.Strings.Status_LoadFailed, vm.StatusMessage);
    }

    [Fact]
    public async Task Message_rows_show_unknown_states_distinctly()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        fixture.Messages.Add(new CachedMessage(
            new MessageSummary { Key = new MessageKey(account.Id, "1"), Subject = "‮gnp.exe", IsRead = null, IsFlagged = null, HasAttachments = null },
            new LocalMessageState { LastOperationKind = MessageOperationKind.MoveToTrash, LastOperationState = OperationState.Pending }));
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        var row = vm.Messages.Single();

        // An unknown server read state (POP3) without a local override counts as unread.
        Assert.Equal(MessageRowViewModel.UnreadGlyph, row.ReadText);
        Assert.True(row.IsUnread);
        Assert.Equal(MessageRowViewModel.UnknownGlyph, row.FlagText);
        Assert.Equal(MessageRowViewModel.UnknownGlyph, row.AttachmentText);
        Assert.Equal(string.Empty, row.SizeText);
        Assert.DoesNotContain('‮', row.Subject);
        Assert.True(row.IsOperationPending);
        Assert.NotEmpty(row.StatusText);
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

        // Let posted continuations finish.
        await Task.Delay(20, CancellationToken.None);
    }
}
