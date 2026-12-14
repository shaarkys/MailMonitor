using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>Commands follow the capabilities of the provider and the access mode of the account.</summary>
public sealed class CapabilityCommandTests
{
    private const ProviderCapabilities Pop3Capabilities =
        ProviderCapabilities.PermanentDelete | ProviderCapabilities.HeadersOnlyRetrieval | ProviderCapabilities.RawMime | ProviderCapabilities.ExactSize;

    private const ProviderCapabilities ImapWithoutMove =
        ProviderCapabilities.Folders | ProviderCapabilities.ServerReadState | ProviderCapabilities.MarkReadUnread
        | ProviderCapabilities.FlagUnflag | ProviderCapabilities.RawMime | ProviderCapabilities.HeadersOnlyRetrieval;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Pop3_marks_read_locally_has_no_flags_or_trash_and_says_why()
    {
        var account = MainViewModelFixture.Account("Pop") with { Protocol = MailProtocol.Pop3 };
        var fixture = new MainViewModelFixture(account) { Capabilities = Pop3Capabilities };
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);

        Assert.True(vm.MarkReadCommand.CanExecute(null));
        Assert.True(vm.MarkUnreadCommand.CanExecute(null));
        Assert.Contains(UiCulture.Format(Strings.Reason_Pop3NoReadState, "Pop"), vm.MarkReadToolTip, StringComparison.Ordinal);
        Assert.False(vm.ToggleFlagCommand.CanExecute(null));
        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        Assert.Equal(UiCulture.Format(Strings.Reason_Pop3NoTrash, "Pop"), vm.MoveToTrashToolTip);
        Assert.Equal(UiCulture.Format(Strings.Reason_Pop3NoFlags, "Pop"), vm.FlagToolTip);
        Assert.True(vm.IsDeletePermanentlyAvailable);
        Assert.True(vm.DeletePermanentlyCommand.CanExecute(null));
        Assert.True(vm.SaveAsEmlCommand.CanExecute(null));
    }

    [Fact]
    public async Task Pop3_mark_read_and_unread_are_stored_locally_without_a_server_call_or_error()
    {
        var account = MainViewModelFixture.Account("Pop") with { Protocol = MailProtocol.Pop3 };
        var fixture = new MainViewModelFixture(account) { Capabilities = Pop3Capabilities };
        fixture.AddMessage(account, "A", isRead: null);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages.Single();
        vm.SetSelection([row]);
        Assert.True(row.IsUnread);

        await vm.MarkReadCommand.ExecuteAsync(null);

        Assert.True(row.IsRead);
        Assert.Equal(string.Empty, row.ReadText);
        Assert.Equal(Strings.Read_ReadLocally, row.ReadToolTip);
        await fixture.Cache.Received(1).SetLocalReadAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.Single() == row.Key), true, Arg.Any<CancellationToken>());

        await vm.MarkUnreadCommand.ExecuteAsync(null);

        Assert.True(row.IsUnread);
        await fixture.Cache.Received(1).SetLocalReadAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.Single() == row.Key), false, Arg.Any<CancellationToken>());
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);
        fixture.Notifier.DidNotReceiveWithAnyArgs().ShowError(default!, default!);
        Assert.Null(row.OperationState);
    }

    [Fact]
    public async Task A_failed_local_read_state_write_is_reported_as_a_failure()
    {
        var account = MainViewModelFixture.Account("Pop") with { Protocol = MailProtocol.Pop3 };
        var fixture = new MainViewModelFixture(account) { Capabilities = Pop3Capabilities };
        fixture.AddMessage(account, "A", isRead: null);
        fixture.Cache.SetLocalReadAsync(Arg.Any<IReadOnlyList<MessageKey>>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Returns<Task<int>>(_ => throw new IOException("disk full (simulated)"));
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        var row = vm.Messages.Single();
        vm.SetSelection([row]);

        await vm.MarkReadCommand.ExecuteAsync(null);

        Assert.True(row.IsUnread);
        fixture.Notifier.ReceivedWithAnyArgs(1).ShowError(default!, default!);
    }

    [Fact]
    public async Task Imap_without_move_or_uidplus_disables_move_to_trash_with_an_explanation()
    {
        var account = MainViewModelFixture.Account("Old server") with { Protocol = MailProtocol.Imap };
        var fixture = new MainViewModelFixture(account) { Capabilities = ImapWithoutMove };
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);

        Assert.True(vm.MarkReadCommand.CanExecute(null));
        Assert.True(vm.ToggleFlagCommand.CanExecute(null));
        Assert.False(vm.MoveToTrashCommand.CanExecute(null));
        Assert.Equal(UiCulture.Format(Strings.Reason_ImapNoMove, "Old server"), vm.MoveToTrashToolTip);
        Assert.False(vm.IsDeletePermanentlyAvailable);
        Assert.False(vm.DeletePermanentlyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Delete_permanently_needs_manage_mode()
    {
        var account = MainViewModelFixture.Account("Archive", AccessMode.ReadOnly) with { Protocol = MailProtocol.Imap };
        var fixture = new MainViewModelFixture(account);
        fixture.AddMessage(account, "A");
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);

        vm.SetSelection([.. vm.Messages]);

        Assert.False(vm.IsDeletePermanentlyAvailable);
        Assert.False(vm.DeletePermanentlyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Delete_permanently_asks_with_a_stronger_confirmation_naming_the_accounts()
    {
        var personal = MainViewModelFixture.Account("Personal") with { Protocol = MailProtocol.Imap };
        var work = MainViewModelFixture.Account("Work") with { Protocol = MailProtocol.Pop3 };
        var fixture = new MainViewModelFixture(personal, work);
        fixture.AddMessage(personal, "A");
        fixture.AddMessage(work, "B");
        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        using var vm = fixture.Create();
        await vm.InitializeAsync(Ct);
        vm.SetSelection([.. vm.Messages]);

        await vm.DeletePermanentlyCommand.ExecuteAsync(null);

        await fixture.Dialogs.Received(1).ConfirmAsync(
            Strings.Confirm_DeletePermanently_Title,
            Arg.Is<string>(m => m.Contains("Personal", StringComparison.Ordinal) && m.Contains("Work", StringComparison.Ordinal)),
            Strings.Confirm_DeletePermanently_Button,
            true);
        await fixture.Operations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, Ct);

        fixture.Dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        await vm.DeletePermanentlyCommand.ExecuteAsync(null);
        await fixture.Operations.Received(2).ExecuteAsync(
            Arg.Is<MessageOperationRequest>(r => r.Kind == MessageOperationKind.DeletePermanently),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Every_operation_kind_has_a_localized_status_name()
    {
        // Compared with the resource of the kind, not with the enum name: in English "Flag" is both.
        foreach (var kind in Enum.GetValues<MessageOperationKind>())
        {
            var name = DisplayFormat.OperationKind(kind);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.Equal(Strings.ResourceManager.GetString("Operation_" + kind, Strings.Culture), name);
        }

        Assert.Equal(
            $"{Strings.Operation_Archive}: {Strings.OperationState_Confirmed}",
            DisplayFormat.OperationStatus(MessageOperationKind.Archive, OperationState.Confirmed));
    }

    [Theory]
    [InlineData("INBOX", true)]
    [InlineData("inbox", true)]
    [InlineData("Projects", false)]
    public void Folder_name_localizes_the_inbox_before_the_folder_list_is_known(string folderId, bool isInbox)
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        var message = fixture.AddMessage(account, "A", folderId: folderId);

        var row = new MessageRowViewModel(message, "Personal", Avalonia.Media.Brushes.Gray, TimeZoneInfo.Utc);
        var labelled = new MessageRowViewModel(message, "Personal", Avalonia.Media.Brushes.Gray, TimeZoneInfo.Utc, "Label");

        Assert.Equal(isInbox ? Strings.Folder_Inbox : folderId, row.FolderName);
        Assert.Equal("Label", labelled.FolderName);
    }

    [Fact]
    public void Status_tooltips_explain_ambiguous_and_rejected_outcomes()
    {
        var account = MainViewModelFixture.Account("Personal");
        var fixture = new MainViewModelFixture(account);
        var message = fixture.AddMessage(account, "A");
        var row = new MessageRowViewModel(message, "Personal", Avalonia.Media.Brushes.Gray, TimeZoneInfo.Utc);

        row.SetOperationStatus(MessageOperationKind.MoveToTrash, OperationState.Ambiguous);
        Assert.Contains(Strings.OperationState_AmbiguousHelp, row.StatusToolTip, StringComparison.Ordinal);

        row.SetOperationStatus(MessageOperationKind.MoveToTrash, OperationState.Rejected);
        Assert.Contains(Strings.OperationState_RejectedHelp, row.StatusToolTip, StringComparison.Ordinal);

        row.SetOperationStatus(MessageOperationKind.MoveToTrash, OperationState.Confirmed);
        Assert.DoesNotContain(Strings.OperationState_AmbiguousHelp, row.StatusToolTip, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MailProtocol.Pop3, MessageOperationKind.Unflag, nameof(Strings.Reason_Pop3NoFlags))]
    [InlineData(MailProtocol.Pop3, MessageOperationKind.MoveToTrash, nameof(Strings.Reason_Pop3NoTrash))]
    [InlineData(MailProtocol.Imap, MessageOperationKind.MoveToTrash, nameof(Strings.Reason_ImapNoMove))]
    [InlineData(MailProtocol.Imap, MessageOperationKind.Flag, nameof(Strings.Reason_CapabilityMissing))]
    public void Capability_reasons_use_protocol_terms(MailProtocol protocol, MessageOperationKind kind, string resourceKey)
    {
        var expected = UiCulture.Format(Strings.ResourceManager.GetString(resourceKey, Strings.Culture)!, "X");

        Assert.Equal(expected, OperationPlanner.CapabilityReason(protocol, kind, "X"));
    }
}
