using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Operations;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Core.Tests.Application;

public sealed class MessageOperationServiceTests : IDisposable
{
    private const ProviderCapabilities AllButDelete =
        ProviderCapabilities.MarkReadUnread | ProviderCapabilities.FlagUnflag | ProviderCapabilities.MoveToTrash
        | ProviderCapabilities.RestoreFromTrash | ProviderCapabilities.Archive | ProviderCapabilities.ReportSpam
        | ProviderCapabilities.MoveToFolder;

    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeAccountService _accounts;
    private readonly FakeProviderRegistry _providers = new() { DefaultCapabilities = AllButDelete };
    private readonly InMemoryMailboxCache _cache = new();
    private readonly MessageOperationService _service;
    private readonly AccountSettings _account = TestAccounts.Mock(accessMode: AccessMode.Manage);

    public MessageOperationServiceTests()
    {
        _accounts = new FakeAccountService(_store);
        _accounts.SetAccounts(_account);
        _service = new MessageOperationService(_accounts, _providers, _cache, Substitute.For<ISyncCoordinator>(), NullLogger<MessageOperationService>.Instance);
        _cache.AddMessage(new MessageSummary { Key = Key("m1") });
        _cache.AddMessage(new MessageSummary { Key = Key("m2") });
    }

    public void Dispose() => _service.Dispose();

    [Fact]
    public async Task ConfirmedOperation_RecordsPendingThenConfirmed_WithoutRemovingMessages()
    {
        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1"), Key("m2")), TestContext.Current.CancellationToken);

        Assert.True(result.AllConfirmed);
        Assert.Equal(
            [OperationState.Pending, OperationState.Confirmed],
            _cache.OperationRecords.Select(r => r.State));
        Assert.All(_cache.OperationRecords, r => Assert.Equal(MessageOperationKind.MoveToTrash, r.Kind));
        Assert.Equal(2, _cache.MessageCount);
        Assert.Single(_providers.For(_account.Id).ExecuteRequests);
        Assert.Equal(0, _providers.OpenLeases);
    }

    [Fact]
    public async Task ConfirmedReadStateChanges_AreKeptAsTheLocalReadState()
    {
        var ct = TestContext.Current.CancellationToken;
        await _cache.MarkNewAsync([Key("m1")], ct);
        await _cache.SetLocalReadAsync([Key("m2")], read: true, ct);

        Assert.True((await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), ct)).AllConfirmed);
        Assert.True((await _service.ExecuteAsync(Request(MessageOperationKind.MarkUnread, Key("m2")), ct)).AllConfirmed);

        var read = (await _cache.GetAsync(Key("m1"), ct))!;
        Assert.True(read.Local.LocalRead);
        Assert.False(read.Local.IsNew);
        Assert.False((await _cache.GetAsync(Key("m2"), ct))!.Local.LocalRead);
    }

    [Fact]
    public async Task MovingAMessageAway_ClearsItsNewFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        await _cache.MarkNewAsync([Key("m1"), Key("m2")], ct);

        await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), ct);

        Assert.False((await _cache.GetAsync(Key("m1"), ct))!.Local.IsNew);
        Assert.True((await _cache.GetAsync(Key("m2"), ct))!.Local.IsNew);
    }

    [Fact]
    public async Task RejectedReadStateChange_DoesNotTouchTheLocalReadState()
    {
        var ct = TestContext.Current.CancellationToken;
        _accounts.SetAccounts(_account with { AccessMode = AccessMode.ReadOnly });

        await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), ct);

        Assert.Null((await _cache.GetAsync(Key("m1"), ct))!.Local.LocalRead);
    }

    [Fact]
    public async Task ReadOnlyAccount_IsRejectedWithoutContactingTheServer()
    {
        _accounts.SetAccounts(_account with { AccessMode = AccessMode.ReadOnly });

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.ReadOnly);
    }

    [Fact]
    public async Task DisabledAccount_IsRejected()
    {
        _accounts.SetAccounts(_account with { IsEnabled = false });

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.AccountDisabled);
    }

    [Fact]
    public async Task UnknownAccount_IsRejected()
    {
        _accounts.SetAccounts();

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.AccountNotFound);
    }

    [Fact]
    public async Task CrossAccountKeys_RejectTheWholeRequest()
    {
        var foreign = new MessageKey(AccountId.New(), "x1");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1"), foreign), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.CrossAccount);
        Assert.Equal(2, result.Outcomes.Count);
    }

    [Fact]
    public async Task MissingCapability_IsRejected()
    {
        var result = await _service.ExecuteAsync(Request(MessageOperationKind.DeletePermanently, Key("m1")), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.CapabilityMissing);
    }

    [Fact]
    public async Task MoveToFolderWithoutTarget_IsRejected()
    {
        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToFolder, Key("m1")), TestContext.Current.CancellationToken);

        AssertRejected(result, MessageOperationService.RejectionCodes.TargetFolderRequired);
    }

    [Fact]
    public async Task EmptyRequest_IsRejectedWithoutOutcomes()
    {
        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead), TestContext.Current.CancellationToken);

        Assert.Empty(result.Outcomes);
        Assert.False(result.AllConfirmed);
        Assert.Empty(_providers.For(_account.Id).ExecuteRequests);
    }

    [Fact]
    public async Task UnavailableProvider_IsRejected()
    {
        _providers.GetProviderFailure = new MailProviderException(ProviderErrorCategory.Configuration, "No provider.");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), TestContext.Current.CancellationToken);

        Assert.All(result.Outcomes, o => Assert.Equal(OperationState.Rejected, o.State));
        Assert.Empty(_cache.OperationRecords);
    }

    [Fact]
    public async Task NetworkFailureOfDestructiveOperation_IsAmbiguous_AndNotRetried()
    {
        var provider = _providers.For(_account.Id);
        provider.ExecuteHandler = (_, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Connection lost.");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.Archive, Key("m1"), Key("m2")), TestContext.Current.CancellationToken);

        Assert.All(result.Outcomes, o => Assert.Equal(OperationState.Ambiguous, o.State));
        Assert.Single(provider.ExecuteRequests);
        Assert.Equal(OperationState.Ambiguous, _cache.OperationRecords[^1].State);
        Assert.Equal(2, _cache.MessageCount);
    }

    [Fact]
    public async Task NetworkFailureOfNonDestructiveOperation_IsFailed()
    {
        _providers.For(_account.Id).ExecuteHandler = (_, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Connection lost.");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1")), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Failed, Assert.Single(result.Outcomes).State);
    }

    [Theory]
    [InlineData(ProviderErrorCategory.AuthenticationFailed)]
    [InlineData(ProviderErrorCategory.TlsFailure)]
    [InlineData(ProviderErrorCategory.PolicyBlocked)]
    [InlineData(ProviderErrorCategory.Throttled)]
    [InlineData(ProviderErrorCategory.NotFound)]
    [InlineData(ProviderErrorCategory.NotSupported)]
    [InlineData(ProviderErrorCategory.LimitExceeded)]
    [InlineData(ProviderErrorCategory.CredentialStoreUnavailable)]
    [InlineData(ProviderErrorCategory.Configuration)]
    public async Task RefusalOfDestructiveOperation_BeforeTheServerActed_IsFailed(ProviderErrorCategory category)
    {
        _providers.For(_account.Id).ExecuteHandler = (_, _) => throw new MailProviderException(category, "Refused.");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), TestContext.Current.CancellationToken);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(OperationState.Failed, outcome.State);
        Assert.Equal(category.ToString(), outcome.ErrorCode);
        Assert.Equal(OperationState.Failed, _cache.OperationRecords[^1].State);
    }

    [Theory]
    [InlineData(ProviderErrorCategory.Protocol)]
    [InlineData(ProviderErrorCategory.Unknown)]
    [InlineData(ProviderErrorCategory.Network)]
    public async Task ErrorAfterTheCommandMayHaveReachedTheServer_OfDestructiveOperation_IsAmbiguous(ProviderErrorCategory category)
    {
        _providers.For(_account.Id).ExecuteHandler = (_, _) => throw new MailProviderException(category, "Connection dropped while reading the response.");

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(result.Outcomes).State);
        Assert.Equal(OperationState.Ambiguous, _cache.OperationRecords[^1].State);
    }

    [Fact]
    public async Task CancellationAfterSending_OfDestructiveOperation_IsAmbiguous()
    {
        _providers.For(_account.Id).ExecuteHandler = (_, _) => throw new OperationCanceledException();

        var destructive = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), TestContext.Current.CancellationToken);
        var harmless = await _service.ExecuteAsync(Request(MessageOperationKind.Flag, Key("m2")), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(destructive.Outcomes).State);
        Assert.Equal(OperationState.Failed, Assert.Single(harmless.Outcomes).State);
    }

    [Fact]
    public async Task UnexpectedException_IsAmbiguousForDestructive_AndFailedOtherwise()
    {
        _providers.For(_account.Id).ExecuteHandler = (_, _) => throw new ObjectDisposedException("provider");

        var destructive = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), TestContext.Current.CancellationToken);
        var harmless = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m2")), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(destructive.Outcomes).State);
        Assert.Equal(MessageOperationService.FailureCodes.Unexpected, destructive.Outcomes[0].ErrorCode);
        Assert.Equal(OperationState.Failed, Assert.Single(harmless.Outcomes).State);
    }

    [Fact]
    public async Task PerMessageOutcomes_AreRecordedIndividually_AndMissingOutcomesAreNotTrusted()
    {
        _providers.For(_account.Id).ExecuteHandler = (request, _) => Task.FromResult(new MessageOperationResult(
            request.OperationId,
            [
                new MessageOperationOutcome(Key("m1"), OperationState.Confirmed),
                new MessageOperationOutcome(new MessageKey(_account.Id, "unrelated"), OperationState.Confirmed),
            ]));

        var result = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1"), Key("m2")), TestContext.Current.CancellationToken);

        Assert.Equal([OperationState.Confirmed, OperationState.Ambiguous], result.Outcomes.Select(o => o.State));
        Assert.DoesNotContain(result.Outcomes, o => o.Key.ProviderMessageId == "unrelated");
        var confirmed = Assert.Single(_cache.OperationRecords, r => r.State == OperationState.Confirmed);
        Assert.Equal([Key("m1")], confirmed.Keys);
        var ambiguous = Assert.Single(_cache.OperationRecords, r => r.State == OperationState.Ambiguous);
        Assert.Equal([Key("m2")], ambiguous.Keys);
    }

    [Fact]
    public async Task PendingOutcome_OfANonDeletion_IsNotTrusted()
    {
        _providers.For(_account.Id).ExecuteHandler = (request, _) => Task.FromResult(new MessageOperationResult(
            request.OperationId,
            [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Pending, "Deferred", "Later."))]));

        var destructive = await _service.ExecuteAsync(Request(MessageOperationKind.MoveToTrash, Key("m1")), TestContext.Current.CancellationToken);
        var harmless = await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m2")), TestContext.Current.CancellationToken);

        Assert.Equal(OperationState.Ambiguous, Assert.Single(destructive.Outcomes).State);
        Assert.Equal(MessageOperationService.FailureCodes.NoOutcomeReported, destructive.Outcomes[0].ErrorCode);
        Assert.Equal(OperationState.Failed, Assert.Single(harmless.Outcomes).State);
        Assert.Equal(0, _service.PendingVerificationCount);
    }

    [Fact]
    public async Task DuplicateKeys_AreSentOnce()
    {
        await _service.ExecuteAsync(Request(MessageOperationKind.MarkRead, Key("m1"), Key("m1")), TestContext.Current.CancellationToken);

        Assert.Equal([Key("m1")], Assert.Single(_providers.For(_account.Id).ExecuteRequests).Messages);
    }

    private MessageKey Key(string id) => new(_account.Id, id);

    private MessageOperationRequest Request(MessageOperationKind kind, params MessageKey[] keys) => new()
    {
        OperationId = Guid.NewGuid(),
        AccountId = _account.Id,
        Kind = kind,
        Messages = keys,
    };

    private void AssertRejected(MessageOperationResult result, string code)
    {
        Assert.NotEmpty(result.Outcomes);
        Assert.All(result.Outcomes, o =>
        {
            Assert.Equal(OperationState.Rejected, o.State);
            Assert.Equal(code, o.ErrorCode);
        });
        Assert.Empty(_providers.For(_account.Id).ExecuteRequests);
        Assert.Empty(_cache.OperationRecords);
    }
}
