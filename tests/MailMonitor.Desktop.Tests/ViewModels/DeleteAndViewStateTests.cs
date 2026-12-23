using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>
/// The main window's persisted view state (Unread only, selected node, sort) and the deletion settings: confirmations,
/// mark-for-deletion mode, "Delete marked" as one batch and the Shift permanent path.
/// </summary>
public sealed class DeleteAndViewStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IReadOnlyList<MessageOperationRequest> Requests(MainViewModelFixture fixture) =>
        [.. fixture.Operations.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IMessageOperationService.ExecuteAsync))
            .Select(c => (MessageOperationRequest)c.GetArguments()[0]!)];

    private static int ConfirmCalls(MainViewModelFixture fixture) =>
        fixture.Dialogs.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IDialogService.ConfirmAsync));

    private static async Task SaveViewStateAsync(MainViewModelFixture fixture, MainWindowViewModel vm)
    {
        fixture.Time.Advance(MainWindowViewModel.ViewStateSaveDelay);
        await vm.PendingViewStateSave;
    }

    // ----- View state ---------------------------------------------------------------------------

    [Fact]
    public async Task Unread_only_for_all_accounts_survives_a_restart()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "Unread");
        fixture.AddMessage(personal, "Read", isRead: true);
        using (var vm = fixture.Create())
        {
            await vm.InitializeAsync(Ct);
            vm.UnreadOnly = true;
            await vm.LastReload;
            await SaveViewStateAsync(fixture, vm);
        }

        Assert.True(fixture.ConfigurationStore.Current.Ui.UnreadOnly);
        fixture.Queries.Clear();
        using var restarted = fixture.Create();
        await restarted.InitializeAsync(Ct);

        Assert.True(restarted.UnreadOnly);
        Assert.IsType<AllAccountsNodeViewModel>(restarted.SelectedNode);
        // The very first query already uses the restored filter.
        Assert.True(fixture.Queries[0].UnreadOnly);
        Assert.Equal("Unread", Assert.Single(restarted.Messages).Subject);
    }

    [Fact]
    public async Task The_view_state_is_saved_once_after_the_quiet_period_and_not_for_search_text()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "Hello");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var before = fixture.ConfigurationStore.SaveCount;

        foreach (var text in new[] { "h", "he", "hel", "hell", "hello" })
        {
            vm.SearchText = text;
        }

        await SaveViewStateAsync(fixture, vm);
        Assert.Equal(before, fixture.ConfigurationStore.SaveCount);

        vm.UnreadOnly = true;
        vm.UnreadOnly = false;
        vm.UnreadOnly = true;
        Assert.Equal(before, fixture.ConfigurationStore.SaveCount);
        await SaveViewStateAsync(fixture, vm);

        Assert.Equal(before + 1, fixture.ConfigurationStore.SaveCount);
        Assert.True(fixture.ConfigurationStore.Current.Ui.UnreadOnly);
    }

    [Fact]
    public async Task Toggling_back_to_the_saved_state_writes_nothing()
    {
        var fixture = new MainViewModelFixture(MainViewModelFixture.Account("Personal"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var before = fixture.ConfigurationStore.SaveCount;

        vm.UnreadOnly = true;
        vm.UnreadOnly = false;
        await SaveViewStateAsync(fixture, vm);

        Assert.Equal(before, fixture.ConfigurationStore.SaveCount);
    }

    [Fact]
    public async Task The_selected_account_and_the_sort_are_restored()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(work, "B");
        using (var vm = fixture.Create())
        {
            await vm.InitializeAsync(Ct);
            vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == work.Id);
            vm.SetSort("Subject", descending: false);
            await vm.LastReload;
            await SaveViewStateAsync(fixture, vm);
        }

        var ui = fixture.ConfigurationStore.Current.Ui;
        Assert.Equal(work.Id, ui.SelectedNavigation?.AccountId);
        Assert.Null(ui.SelectedNavigation?.FolderId);
        Assert.Equal("Subject", ui.SortColumn);
        Assert.False(ui.SortDescending);

        fixture.Queries.Clear();
        using var restarted = fixture.Create();
        await restarted.InitializeAsync(Ct);

        var node = Assert.IsType<AccountNodeViewModel>(restarted.SelectedNode);
        Assert.Equal(work.Id, node.Settings.Id);
        Assert.Equal([work.Id], fixture.Queries[0].Accounts);
        Assert.Equal("B", Assert.Single(restarted.Messages).Subject);
        Assert.Equal("Subject", restarted.InitialUiPreferences.SortColumn);
    }

    [Fact]
    public async Task A_removed_account_falls_back_to_all_accounts()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.ConfigurationStore.Current = new AppConfiguration
        {
            Ui = new UiPreferences { SelectedNavigation = new NavigationSelection { AccountId = AccountId.New(), FolderId = "inbox" } },
        };
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);
        await vm.FolderRestore;

        Assert.IsType<AllAccountsNodeViewModel>(vm.SelectedNode);
        Assert.Empty(fixture.Queries[0].Accounts);
    }

    [Fact]
    public async Task A_saved_folder_is_selected_after_the_folder_list_loaded()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        using (var probe = fixture.Create())
        {
            await probe.InitializeAsync(Ct);
            var account = probe.Navigation.OfType<AccountNodeViewModel>().Single();
            account.IsExpanded = true;
            await account.FolderLoad;
            probe.SelectedNode = account.Children.OfType<FolderNodeViewModel>().First();
            await SaveViewStateAsync(fixture, probe);
        }

        var saved = fixture.ConfigurationStore.Current.Ui.SelectedNavigation;
        Assert.Equal(personal.Id, saved?.AccountId);
        Assert.NotNull(saved?.FolderId);
        var saves = fixture.ConfigurationStore.SaveCount;

        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        await vm.FolderRestore;

        var folder = Assert.IsType<FolderNodeViewModel>(vm.SelectedNode);
        Assert.Equal(saved!.FolderId, folder.FolderId);
        await SaveViewStateAsync(fixture, vm);
        Assert.Equal(saves, fixture.ConfigurationStore.SaveCount);
    }

    [Fact]
    public async Task A_folder_that_is_no_longer_shown_falls_back_to_its_account()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.ConfigurationStore.Current = new AppConfiguration
        {
            Ui = new UiPreferences { SelectedNavigation = new NavigationSelection { AccountId = personal.Id, FolderId = "gone" } },
        };
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);
        await vm.FolderRestore;

        var node = Assert.IsType<AccountNodeViewModel>(vm.SelectedNode);
        Assert.Equal(personal.Id, node.Settings.Id);
        await SaveViewStateAsync(fixture, vm);
        Assert.Null(fixture.ConfigurationStore.Current.Ui.SelectedNavigation?.FolderId);
    }

    [Fact]
    public async Task The_layout_save_at_exit_includes_the_view_state()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.UnreadOnly = true;
        vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single();

        await vm.SaveUiPreferencesAsync(vm.InitialUiPreferences, Ct);

        var ui = fixture.ConfigurationStore.Current.Ui;
        Assert.True(ui.UnreadOnly);
        Assert.Equal(personal.Id, ui.SelectedNavigation?.AccountId);
    }

    // ----- Confirmations ------------------------------------------------------------------------

    [Fact]
    public async Task Move_to_trash_without_confirmation_when_the_setting_is_off()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { ConfirmMoveToTrash = false } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(0, ConfirmCalls(fixture));
        Assert.Equal(MessageOperationKind.MoveToTrash, Assert.Single(Requests(fixture)).Kind);
    }

    [Fact]
    public async Task Move_to_trash_asks_by_default_and_a_cancel_sends_nothing()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(1, ConfirmCalls(fixture));
        Assert.Empty(Requests(fixture));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Permanent_deletion_honours_its_confirmation_setting(bool confirm, int expectedDialogs)
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { ConfirmPermanentDelete = confirm } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeletePermanentlyCommand.ExecuteAsync(null);

        Assert.Equal(expectedDialogs, ConfirmCalls(fixture));
        Assert.Equal(MessageOperationKind.DeletePermanently, Assert.Single(Requests(fixture)).Kind);
    }

    // ----- Shift: delete permanently ------------------------------------------------------------

    [Fact]
    public async Task Shift_delete_deletes_permanently_and_bypasses_trash_and_mark_mode()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);
        Assert.True(vm.IsMarkMode);

        await vm.DeletePermanentlyNowCommand.ExecuteAsync(null);

        var request = Assert.Single(Requests(fixture));
        Assert.Equal(MessageOperationKind.DeletePermanently, request.Kind);
        Assert.False(vm.Messages[0].IsMarkedForDelete);
        await fixture.Cache.DidNotReceiveWithAnyArgs().SetMarkedForDeleteAsync(default!, default, Ct);
    }

    [Fact]
    public async Task Shift_click_on_the_trash_button_runs_the_permanent_path()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        vm.PermanentDeleteModifier = true;
        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(MessageOperationKind.DeletePermanently, Assert.Single(Requests(fixture)).Kind);
        Assert.Contains(Strings.Tip_ShiftDeletesPermanently, vm.DeleteToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shift_delete_is_refused_with_the_reason_when_the_provider_cannot_delete_permanently()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.Capabilities &= ~ProviderCapabilities.PermanentDelete;
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeletePermanentlyNowCommand.ExecuteAsync(null);

        Assert.Empty(Requests(fixture));
        Assert.Equal(0, ConfirmCalls(fixture));
        Assert.Contains("Personal", vm.StatusMessage, StringComparison.Ordinal);
        await fixture.Dialogs.Received(1).ShowMessageAsync(Strings.Confirm_DeletePermanently_Title, vm.StatusMessage);
    }

    [Fact]
    public async Task Shift_delete_is_refused_for_a_read_only_account()
    {
        var archive = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(archive);
        fixture.AddMessage(archive, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeleteSelectionAsync(permanent: true);

        Assert.Empty(Requests(fixture));
        Assert.Contains("Archive", vm.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.DeleteCommand.CanExecute(null));
    }

    // ----- Mark for deletion --------------------------------------------------------------------

    [Fact]
    public async Task In_mark_mode_delete_marks_and_a_second_delete_unmarks()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(personal, "B");
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.All(vm.Messages, r => Assert.True(r.IsMarkedForDelete));
        Assert.All(vm.Messages, r => Assert.Equal(MessageRowViewModel.MarkedOpacityFor(vm.IsDarkTheme), r.RowOpacity));

        // The light theme dims less, so the struck-through text stays readable; the dark theme dims more.
        vm.IsDarkTheme = false;
        Assert.All(vm.Messages, r => Assert.Equal(MessageRowViewModel.MarkedRowOpacityLight, r.RowOpacity));
        vm.IsDarkTheme = true;
        Assert.All(vm.Messages, r => Assert.Equal(MessageRowViewModel.MarkedRowOpacity, r.RowOpacity));
        Assert.All(fixture.Messages, m => Assert.True(m.Local.MarkedForDelete));
        Assert.Empty(Requests(fixture));
        Assert.Equal(0, ConfirmCalls(fixture));
        fixture.Time.Advance(MainWindowViewModel.CountsDebounce);
        await vm.PendingCountsRun;
        Assert.Equal(2, vm.MarkedCount);
        Assert.True(vm.ShowDeleteMarked);
        Assert.Equal(UiCulture.Format(Strings.Command_DeleteMarked, 2), vm.DeleteMarkedText);

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.All(vm.Messages, r => Assert.False(r.IsMarkedForDelete));
        fixture.Time.Advance(MainWindowViewModel.CountsDebounce);
        await vm.PendingCountsRun;
        Assert.Equal(0, vm.MarkedCount);
        Assert.Empty(Requests(fixture));
    }

    [Fact]
    public async Task A_partly_marked_selection_is_marked_completely()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(personal, "B");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        await vm.ToggleMarksAsync([vm.Messages[0]]);

        await vm.ToggleMarksAsync([.. vm.Messages]);

        Assert.All(vm.Messages, r => Assert.True(r.IsMarkedForDelete));
    }

    [Fact]
    public async Task Marks_are_loaded_from_the_cache_on_start()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        var marked = fixture.AddMessage(personal, "Marked");
        fixture.AddMessage(personal, "Plain");
        fixture.Messages[0] = marked with { Local = marked.Local with { MarkedForDelete = true } };
        using var vm = fixture.Create();

        await vm.InitializeAsync(Ct);

        Assert.Equal(1, vm.MarkedCount);
        Assert.True(vm.Messages.Single(r => r.Subject == "Marked").IsMarkedForDelete);
        Assert.False(vm.Messages.Single(r => r.Subject == "Plain").IsMarkedForDelete);
        Assert.True(vm.HasMarked);
        Assert.Equal(UiCount("Status_Marked", 1), vm.MarkedCountText);
    }

    [Fact]
    public async Task Delete_marked_moves_every_marked_message_in_one_batch_per_account_after_one_confirmation()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var work = MainViewModelFixture.Account("Work");
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "P1");
        fixture.AddMessage(work, "W1");
        fixture.AddMessage(personal, "P2");
        fixture.AddMessage(work, "Kept");
        for (var i = 0; i < 3; i++)
        {
            fixture.Messages[i] = fixture.Messages[i] with { Local = fixture.Messages[i].Local with { MarkedForDelete = true } };
        }

        string? confirmation = null;
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(call =>
            {
                confirmation = call.ArgAt<string>(1);
                return Task.FromResult(true);
            });
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        // Only the work account is shown: marks of the other account are deleted all the same.
        vm.SelectedNode = vm.Navigation.OfType<AccountNodeViewModel>().Single(n => n.Settings.Id == work.Id);
        await vm.LastReload;
        Assert.Equal(3, vm.MarkedCount);
        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        Assert.Equal(1, ConfirmCalls(fixture));
        Assert.NotNull(confirmation);
        Assert.Contains("Personal (2)", confirmation, StringComparison.Ordinal);
        Assert.Contains("Work (1)", confirmation, StringComparison.Ordinal);
        Assert.Equal(UiCount("Confirm_DeleteMarked_Message", 3, "Personal (2), Work (1)"), confirmation);
        var requests = Requests(fixture);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal(MessageOperationKind.MoveToTrash, r.Kind));
        Assert.All(requests, r => Assert.All(r.Messages, k => Assert.Equal(r.AccountId, k.AccountId)));
        Assert.Equal(2, requests.Single(r => r.AccountId == personal.Id).Messages.Count);
        var workKeys = requests.Single(r => r.AccountId == work.Id).Messages;
        Assert.Equal(fixture.Messages[1].Summary.Key, Assert.Single(workKeys));

        // Confirmed moves lose their marks at once; a second "Delete marked" has nothing to send.
        Assert.All(fixture.Messages.Take(3), m => Assert.False(m.Local.MarkedForDelete));
        fixture.Time.Advance(MainWindowViewModel.CountsDebounce);
        await vm.PendingCountsRun;
        Assert.Equal(0, vm.MarkedCount);
        Assert.False(vm.DeleteMarkedCommand.CanExecute(null));
    }

    [Fact]
    public async Task Delete_marked_without_confirmation_when_the_setting_is_off()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        var message = fixture.AddMessage(personal, "P1");
        fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { ConfirmMoveToTrash = false } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        Assert.Equal(0, ConfirmCalls(fixture));
        Assert.Equal(MessageOperationKind.MoveToTrash, Assert.Single(Requests(fixture)).Kind);
    }

    [Fact]
    public async Task Delete_marked_skips_accounts_that_cannot_move_to_trash_and_keeps_their_marks()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var archive = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(personal, archive);
        fixture.AddMessage(personal, "P1");
        fixture.AddMessage(archive, "A1");
        for (var i = 0; i < 2; i++)
        {
            fixture.Messages[i] = fixture.Messages[i] with { Local = fixture.Messages[i].Local with { MarkedForDelete = true } };
        }

        string? confirmation = null;
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(call =>
            {
                confirmation = call.ArgAt<string>(1);
                return Task.FromResult(true);
            });
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { ConfirmMoveToTrash = false } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        // The skipped account is always explained, even with the confirmation turned off.
        Assert.Equal(1, ConfirmCalls(fixture));
        Assert.Contains("Archive", confirmation, StringComparison.Ordinal);
        var request = Assert.Single(Requests(fixture));
        Assert.Equal(personal.Id, request.AccountId);
        Assert.True(fixture.Messages[1].Local.MarkedForDelete);
        Assert.False(fixture.Messages[0].Local.MarkedForDelete);
    }

    [Fact]
    public async Task Delete_marked_does_nothing_when_no_account_allows_it()
    {
        var archive = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly);
        var fixture = new MainViewModelFixture(archive);
        var message = fixture.AddMessage(archive, "A1");
        fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        Assert.Empty(Requests(fixture));
        Assert.Equal(0, ConfirmCalls(fixture));
        Assert.Contains("Archive", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_move_keeps_the_mark()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        var message = fixture.AddMessage(personal, "P1");
        fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
        fixture.ConfigurationStore.Current = new AppConfiguration { General = new GeneralSettings { ConfirmMoveToTrash = false } };
        fixture.Operations.Configure()
            .ExecuteAsync(Arg.Any<MessageOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<MessageOperationRequest>();
                return Task.FromResult(new MessageOperationResult(
                    request.OperationId,
                    [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Failed))]));
            });
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        Assert.Single(Requests(fixture));
        Assert.True(fixture.Messages[0].Local.MarkedForDelete);
        Assert.True(vm.Messages[0].IsMarkedForDelete);
    }

    [Fact]
    public async Task Cancelling_delete_marked_sends_nothing_and_keeps_the_marks()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        var message = fixture.AddMessage(personal, "P1");
        fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        Assert.Empty(Requests(fixture));
        Assert.True(fixture.Messages[0].Local.MarkedForDelete);
        Assert.Equal(Strings.Status_Cancelled, vm.StatusMessage);
    }

    [Fact]
    public async Task Unmark_all_clears_every_mark()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "P1");
        fixture.AddMessage(personal, "P2");
        for (var i = 0; i < 2; i++)
        {
            fixture.Messages[i] = fixture.Messages[i] with { Local = fixture.Messages[i].Local with { MarkedForDelete = true } };
        }

        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        Assert.True(vm.UnmarkAllCommand.CanExecute(null));

        await vm.UnmarkAllCommand.ExecuteAsync(null);

        Assert.All(fixture.Messages, m => Assert.False(m.Local.MarkedForDelete));
        Assert.All(vm.Messages, r => Assert.False(r.IsMarkedForDelete));
        fixture.Time.Advance(MainWindowViewModel.CountsDebounce);
        await vm.PendingCountsRun;
        Assert.False(vm.DeleteMarkedCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_mark_write_leaves_the_rows_unchanged()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "P1");
        fixture.Cache.Configure()
            .SetMarkedForDeleteAsync(Arg.Any<IReadOnlyList<MessageKey>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("disk"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.ToggleMarksAsync([.. vm.Messages]);

        Assert.False(vm.Messages[0].IsMarkedForDelete);
        Assert.Equal(Strings.Status_MarkFailed, vm.StatusMessage);
    }

    [Fact]
    public async Task Changing_the_delete_mode_in_the_settings_applies_live()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        Assert.False(vm.ShowDeleteMarked);
        Assert.Equal(Strings.Command_MoveToTrash, vm.DeleteCommandText);
        Assert.Equal(Strings.Toolbar_Trash, vm.DeleteButtonLabel);

        await fixture.Configuration.UpdateGeneralAsync(g => g with { DeleteMode = DeleteMode.MarkForDeletion, ConfirmMoveToTrash = false }, Ct);

        Assert.True(vm.IsMarkMode);
        Assert.True(vm.ShowDeleteMarked);
        Assert.False(vm.ConfirmMoveToTrash);
        Assert.Equal(Strings.Command_ToggleMarkForDeletion, vm.DeleteCommandText);
        Assert.Equal(Strings.Toolbar_MarkForDeletion, vm.DeleteButtonLabel);
    }

    // ----- Message window ------------------------------------------------------------------------

    private static async Task<(MainViewModelFixture Fixture, MainWindowViewModel Vm, MessageWindowViewModel Window)> OpenWindowAsync(
        GeneralSettings general)
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(personal, "B");
        fixture.ConfigurationStore.Current = new AppConfiguration { General = general };
        var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages[0];
        vm.SetSelection([row]);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        return (fixture, vm, Assert.Single(vm.MessageWindows));
    }

    [Fact]
    public async Task Delete_in_the_message_window_marks_in_mark_mode_and_sends_nothing()
    {
        var (fixture, vm, window) = await OpenWindowAsync(
            new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion, ConfirmMoveToTrash = false });
        using var _ = vm;
        Assert.Equal(Strings.Toolbar_MarkForDeletion, window.DeleteButtonLabel);
        Assert.Contains(Strings.Tip_MarkForDeletion, window.DeleteToolTip, StringComparison.Ordinal);
        Assert.Contains(Strings.Tip_ShiftDeletesPermanently, window.DeleteToolTip, StringComparison.Ordinal);
        Assert.True(window.DeleteCommand.CanExecute(null));

        await window.DeleteCommand.ExecuteAsync(null);

        Assert.True(window.Row.IsMarkedForDelete);
        Assert.True(fixture.Messages[0].Local.MarkedForDelete);
        Assert.False(fixture.Messages[1].Local.MarkedForDelete);
        Assert.Empty(Requests(fixture));
        Assert.Equal(0, ConfirmCalls(fixture));

        // Pressed again: unmarked (toggle), still nothing sent.
        await window.DeleteCommand.ExecuteAsync(null);
        Assert.False(window.Row.IsMarkedForDelete);
        Assert.Empty(Requests(fixture));
    }

    [Fact]
    public async Task Delete_in_the_message_window_moves_to_trash_in_immediate_mode()
    {
        var (fixture, vm, window) = await OpenWindowAsync(new GeneralSettings { ConfirmMoveToTrash = false });
        using var _ = vm;
        Assert.Equal(Strings.Toolbar_Trash, window.DeleteButtonLabel);

        await window.DeleteCommand.ExecuteAsync(null);

        var request = Assert.Single(Requests(fixture));
        Assert.Equal(MessageOperationKind.MoveToTrash, request.Kind);
        Assert.Equal(window.Key, Assert.Single(request.Messages));
    }

    [Fact]
    public async Task Shift_delete_in_the_message_window_deletes_permanently_and_bypasses_mark_mode()
    {
        var (fixture, vm, window) = await OpenWindowAsync(
            new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion, ConfirmPermanentDelete = false });
        using var _ = vm;

        await window.DeletePermanentlyNowCommand.ExecuteAsync(null);

        var request = Assert.Single(Requests(fixture));
        Assert.Equal(MessageOperationKind.DeletePermanently, request.Kind);
        Assert.Equal(window.Key, Assert.Single(request.Messages));
        await fixture.Cache.DidNotReceiveWithAnyArgs().SetMarkedForDeleteAsync(default!, default, Ct);
    }

    [Fact]
    public async Task Shift_click_on_the_message_window_delete_button_runs_the_permanent_path()
    {
        var (fixture, vm, window) = await OpenWindowAsync(new GeneralSettings { DeleteMode = DeleteMode.MarkForDeletion });
        using var _ = vm;
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);

        window.PermanentDeleteModifier = true;
        await window.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(MessageOperationKind.DeletePermanently, Assert.Single(Requests(fixture)).Kind);
        Assert.Equal(1, ConfirmCalls(fixture));
    }

    [Fact]
    public async Task Shift_delete_in_the_message_window_is_refused_without_permanent_delete()
    {
        var personal = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(personal);
        fixture.Capabilities &= ~ProviderCapabilities.PermanentDelete;
        fixture.AddMessage(personal, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages[0];
        vm.SetSelection([row]);
        vm.ActivateMessage(row, MessageActivation.DoubleClick);
        var window = Assert.Single(vm.MessageWindows);

        await window.DeletePermanentlyNowCommand.ExecuteAsync(null);

        Assert.Empty(Requests(fixture));
        Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
        await fixture.Dialogs.Received(1).ShowMessageAsync(Strings.Confirm_DeletePermanently_Title, vm.StatusMessage);
    }

    [Fact]
    public async Task Changing_the_delete_mode_updates_open_message_windows()
    {
        var (fixture, vm, window) = await OpenWindowAsync(new GeneralSettings());
        using var _ = vm;
        var changed = new List<string?>();
        window.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await fixture.Configuration.UpdateGeneralAsync(g => g with { DeleteMode = DeleteMode.MarkForDeletion }, Ct);

        Assert.Contains(nameof(MessageWindowViewModel.DeleteButtonLabel), changed);
        Assert.Equal(Strings.Toolbar_MarkForDeletion, window.DeleteButtonLabel);
    }

    [Fact]
    public async Task Delete_marked_tells_pop3_users_how_to_delete_their_marked_messages()
    {
        var pop = MainViewModelFixture.Account("Pop") with { Protocol = MailProtocol.Pop3 };
        var fixture = new MainViewModelFixture(pop)
        {
            Capabilities = ProviderCapabilities.PermanentDelete | ProviderCapabilities.HeadersOnlyRetrieval
                | ProviderCapabilities.RawMime | ProviderCapabilities.ExactSize,
        };
        var message = fixture.AddMessage(pop, "P1");
        fixture.Messages[0] = message with { Local = message.Local with { MarkedForDelete = true } };
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        await vm.DeleteMarkedCommand.ExecuteAsync(null);

        // Nothing is deleted (Delete marked never deletes permanently); the dialog explains the reason and Shift+Delete.
        Assert.Empty(Requests(fixture));
        Assert.True(fixture.Messages[0].Local.MarkedForDelete);
        await fixture.Dialogs.Received(1).ShowMessageAsync(
            Strings.Confirm_DeleteMarked_Title,
            Arg.Is<string>(m => m.Contains(Strings.Confirm_DeleteMarked_PermanentHint, StringComparison.Ordinal)
                && m.Contains(UiCulture.Format(Strings.Reason_Pop3NoTrash, "Pop"), StringComparison.Ordinal)));
    }

    private static string UiCount(string prefix, long count, params object[] extra) =>
        UiCulture.FormatCount(prefix, count, extra);
}
