using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Tests.ViewModels;

public sealed class OperationPlannerTests
{
    private static readonly ProviderCapabilities All = (ProviderCapabilities)long.MaxValue;

    [Fact]
    public void Requests_never_span_accounts_and_keep_first_appearance_order()
    {
        var a = AccountId.New();
        var b = AccountId.New();
        MessageKey[] selection = [new(b, "1"), new(a, "2"), new(b, "3"), new(a, "2")];

        var requests = OperationPlanner.BuildRequests(selection, MessageOperationKind.MoveToTrash, Guid.NewGuid);

        Assert.Equal(2, requests.Count);
        Assert.Equal(b, requests[0].AccountId);
        Assert.Equal(["1", "3"], requests[0].Messages.Select(k => k.ProviderMessageId));
        Assert.Equal(a, requests[1].AccountId);
        Assert.Equal(["2"], requests[1].Messages.Select(k => k.ProviderMessageId));
        Assert.NotEqual(requests[0].OperationId, requests[1].OperationId);
    }

    [Fact]
    public void Empty_selection_is_denied()
    {
        var result = OperationPlanner.Evaluate([], MessageOperationKind.MarkRead, _ => null, _ => All);

        Assert.False(result.IsAllowed);
        Assert.NotNull(result.Reason);
    }

    [Theory]
    [InlineData(AccessMode.ReadOnly, true, false)]
    [InlineData(AccessMode.Manage, false, false)]
    [InlineData(AccessMode.Manage, true, true)]
    public void Access_mode_and_enabled_state_decide(AccessMode mode, bool enabled, bool expected)
    {
        var account = MainViewModelFixture.Account("Acc", mode, enabled);

        var result = OperationPlanner.Evaluate([new MessageKey(account.Id, "1")], MessageOperationKind.Flag, _ => account, _ => All);

        Assert.Equal(expected, result.IsAllowed);
        if (!expected)
        {
            Assert.Contains("Acc", result.Reason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(AccessMode.ReadOnly, true, false)]
    [InlineData(AccessMode.Manage, false, false)]
    [InlineData(AccessMode.Manage, true, true)]
    public void Read_state_is_always_allowed_and_notes_when_it_stays_local(AccessMode mode, bool enabled, bool onServer)
    {
        var account = MainViewModelFixture.Account("Acc", mode, enabled);

        foreach (var kind in new[] { MessageOperationKind.MarkRead, MessageOperationKind.MarkUnread })
        {
            var result = OperationPlanner.Evaluate([new MessageKey(account.Id, "1")], kind, _ => account, _ => All);

            Assert.True(result.IsAllowed);
            Assert.Null(result.Reason);
            Assert.Equal(onServer, result.Note is null);
            Assert.Equal(onServer, OperationPlanner.UsesServerReadState(account, All));
        }
    }

    [Fact]
    public void Read_state_without_server_support_is_kept_locally()
    {
        var account = MainViewModelFixture.Account("Acc") with { Protocol = MailProtocol.Pop3 };
        var caps = All & ~ProviderCapabilities.MarkReadUnread;

        var result = OperationPlanner.Evaluate([new MessageKey(account.Id, "1")], MessageOperationKind.MarkRead, _ => account, _ => caps);

        Assert.True(result.IsAllowed);
        Assert.NotNull(result.Note);
        Assert.False(OperationPlanner.UsesServerReadState(account, caps));
        Assert.Contains(result.Note!, result.Describe("Tip"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MessageOperationKind.MarkRead)]
    [InlineData(MessageOperationKind.MarkUnread)]
    public void Managed_imap_account_with_an_unavailable_provider_is_refused_not_marked_locally(MessageOperationKind kind)
    {
        // CapabilitiesOf reports None when the provider cannot be acquired; an explicit mark must not silently stay local.
        var account = MainViewModelFixture.Account("Acc") with { Protocol = MailProtocol.Imap };

        var result = OperationPlanner.Evaluate([new MessageKey(account.Id, "1")], kind, _ => account, _ => ProviderCapabilities.None);

        Assert.False(result.IsAllowed);
        Assert.Contains("Acc", result.Reason, StringComparison.Ordinal);

        // Read-only or disabled IMAP accounts still mark locally.
        var readOnly = account with { AccessMode = AccessMode.ReadOnly };
        Assert.True(OperationPlanner.Evaluate([new MessageKey(readOnly.Id, "1")], kind, _ => readOnly, _ => ProviderCapabilities.None).IsAllowed);
    }

    [Fact]
    public void Missing_capability_is_denied()
    {
        var account = MainViewModelFixture.Account("Acc");

        var result = OperationPlanner.Evaluate(
            [new MessageKey(account.Id, "1")],
            MessageOperationKind.MoveToTrash,
            _ => account,
            _ => ProviderCapabilities.MarkReadUnread);

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Unknown_account_is_denied()
    {
        var result = OperationPlanner.Evaluate([new MessageKey(AccountId.New(), "1")], MessageOperationKind.MarkRead, _ => null, _ => All);

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Account_description_counts_messages_per_account()
    {
        var a = MainViewModelFixture.Account("Alpha");
        var b = MainViewModelFixture.Account("Beta");
        var lookup = new Dictionary<AccountId, AccountSettings> { [a.Id] = a, [b.Id] = b };

        var text = OperationPlanner.DescribeAccounts(
            [new MessageKey(a.Id, "1"), new MessageKey(b.Id, "2"), new MessageKey(a.Id, "3")],
            id => lookup[id]);

        Assert.Equal("Alpha (2), Beta (1)", text);
    }
}
