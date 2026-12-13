using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Operations;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Core.Tests.Application;

/// <summary>
/// Re-verification of permanent deletions a provider reported as <see cref="OperationState.Pending"/> (POP3 LOGIN-DELAY)
/// by the account's next successful synchronizations.
/// </summary>
public sealed class PendingDeletionVerificationTests : IDisposable
{
    private const string Scope = "inbox";

    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeAccountService _accounts;
    private readonly FakeProviderRegistry _providers = new() { DefaultCapabilities = ProviderCapabilities.PermanentDelete };
    private readonly InMemoryMailboxCache _cache = new();
    private readonly ISyncCoordinator _sync = Substitute.For<ISyncCoordinator>();
    private readonly AccountSettings _account = Pop3Account();
    private readonly List<PendingOperationResolvedEventArgs> _resolved = [];
    private readonly MessageOperationService _service;

    public PendingDeletionVerificationTests()
    {
        _accounts = new FakeAccountService(_store);
        _accounts.SetAccounts(_account);
        _service = CreateService(_cache);
        _cache.AddMessage(new MessageSummary { Key = Key("m1") }, Scope);
        _cache.AddMessage(new MessageSummary { Key = Key("m2") }, Scope);
        _providers.For(_account.Id).ExecuteHandler = (request, _) => Task.FromResult(new MessageOperationResult(
            request.OperationId,
            [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Pending, "VerificationDeferred", "Deletion was requested; the server allows the confirming login only later."))]));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _service.Dispose();

    [Fact]
    public async Task PendingDeletion_StaysPending_AndIsTracked()
    {
        var result = await DeleteAsync("m1");

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(OperationState.Pending, outcome.State);
        Assert.Equal("VerificationDeferred", outcome.ErrorCode);
        Assert.Equal([OperationState.Pending, OperationState.Pending], _cache.OperationRecords.Select(r => r.State));
        Assert.Equal(OperationState.Pending, (await _cache.GetAsync(Key("m1"), Ct))!.Local.LastOperationState);
        Assert.Equal(1, _service.PendingVerificationCount);
        Assert.Single(_providers.For(_account.Id).ExecuteRequests);
    }

    [Fact]
    public async Task MessageGoneAfterTheNextSync_IsConfirmed()
    {
        await DeleteAsync("m1");

        await ApplyListingAsync("m2");
        await CompleteCycleAsync(success: true);

        var record = _cache.OperationRecords[^1];
        Assert.Equal(OperationState.Confirmed, record.State);
        Assert.Equal(MessageOperationKind.DeletePermanently, record.Kind);
        Assert.Equal([Key("m1")], record.Keys);
        var resolved = Assert.Single(_resolved);
        Assert.Equal(_account.Id, resolved.AccountId);
        Assert.Equal(OperationState.Confirmed, resolved.Outcome.State);
        Assert.Equal(Key("m1"), resolved.Outcome.Key);
        Assert.Equal(0, _service.PendingVerificationCount);

        // Resolved deletions are not looked at again, and nothing is ever sent to the server again.
        await CompleteCycleAsync(success: true);
        Assert.Single(_resolved);
        Assert.Single(_providers.For(_account.Id).ExecuteRequests);
    }

    [Fact]
    public async Task MessageStillPresentAfterTwoSuccessfulSyncs_IsFailed_WithExplanation()
    {
        await DeleteAsync("m1");

        // The first cycle may have listed the mailbox before the deleting session's QUIT: not conclusive.
        await CompleteCycleAsync(success: true);
        Assert.Empty(_resolved);
        Assert.Equal(1, _service.PendingVerificationCount);
        Assert.DoesNotContain(_cache.OperationRecords, r => r.State == OperationState.Failed);

        await CompleteCycleAsync(success: true);

        var resolved = Assert.Single(_resolved);
        Assert.Equal(OperationState.Failed, resolved.Outcome.State);
        Assert.Equal(MessageOperationService.FailureCodes.DeletionNotApplied, resolved.Outcome.ErrorCode);
        Assert.Contains("still on the server", resolved.Outcome.Detail, StringComparison.Ordinal);
        Assert.Equal(OperationState.Failed, (await _cache.GetAsync(Key("m1"), Ct))!.Local.LastOperationState);
        Assert.Equal(0, _service.PendingVerificationCount);
        Assert.Single(_providers.For(_account.Id).ExecuteRequests);
    }

    [Fact]
    public async Task FailedCycles_AndOtherAccounts_DoNotCount()
    {
        await DeleteAsync("m1");

        for (var i = 0; i < 5; i++)
        {
            await CompleteCycleAsync(success: false);
            await CompleteCycleAsync(success: true, AccountId.New());
        }

        Assert.Empty(_resolved);
        Assert.Equal(1, _service.PendingVerificationCount);
        Assert.Equal(OperationState.Pending, (await _cache.GetAsync(Key("m1"), Ct))!.Local.LastOperationState);
    }

    [Fact]
    public async Task LaterOperationOnTheMessage_SupersedesTheVerification()
    {
        await DeleteAsync("m1");

        // The user retried and the retry was confirmed (or another operation replaced the state).
        await _cache.RecordOperationStateAsync([Key("m1")], MessageOperationKind.DeletePermanently, OperationState.Ambiguous, Ct);
        var records = _cache.OperationRecords.Count;
        await CompleteCycleAsync(success: true);
        await CompleteCycleAsync(success: true);

        Assert.Empty(_resolved);
        Assert.Equal(records, _cache.OperationRecords.Count);
        Assert.Equal(0, _service.PendingVerificationCount);
    }

    [Fact]
    public async Task RepeatedDeletion_RestartsTheCount()
    {
        await DeleteAsync("m1");
        await CompleteCycleAsync(success: true);

        await DeleteAsync("m1");
        await CompleteCycleAsync(success: true);
        Assert.Empty(_resolved);

        await CompleteCycleAsync(success: true);
        Assert.Equal(OperationState.Failed, Assert.Single(_resolved).Outcome.State);
    }

    [Fact]
    public async Task PendingStateLeftInTheCache_IsAdoptedAfterRestart_ForPop3Accounts()
    {
        // A previous run recorded the pending deletion and ended before it was resolved.
        await _cache.RecordOperationStateAsync([Key("m1")], MessageOperationKind.DeletePermanently, OperationState.Pending, Ct);
        await _cache.RecordOperationStateAsync([Key("m2")], MessageOperationKind.MoveToTrash, OperationState.Pending, Ct);
        _service.Dispose(); // the previous process ended
        using var restarted = CreateService(_cache);

        await CompleteCycleAsync(success: true, service: restarted);
        Assert.Equal(1, restarted.PendingVerificationCount);
        await CompleteCycleAsync(success: true, service: restarted);

        var resolved = Assert.Single(_resolved);
        Assert.Equal(Key("m1"), resolved.Outcome.Key);
        Assert.Equal(OperationState.Failed, resolved.Outcome.State);
        Assert.Equal(OperationState.Pending, (await _cache.GetAsync(Key("m2"), Ct))!.Local.LastOperationState);
    }

    [Fact]
    public async Task AdoptedPendingDeletion_OfAMessageThatIsGone_IsConfirmed()
    {
        await _cache.RecordOperationStateAsync([Key("m1")], MessageOperationKind.DeletePermanently, OperationState.Pending, Ct);
        _service.Dispose(); // the previous process ended
        using var restarted = CreateService(_cache);

        // The adopting cycle sees it still cached; the next listing no longer contains it.
        await CompleteCycleAsync(success: true, service: restarted);
        await ApplyListingAsync("m2");
        await CompleteCycleAsync(success: true, service: restarted);

        Assert.Equal(OperationState.Confirmed, Assert.Single(_resolved).Outcome.State);
    }

    [Fact]
    public async Task PendingStateOfNonPop3Accounts_IsNotAdopted()
    {
        var imap = TestAccounts.Imap() with { AccessMode = AccessMode.Manage };
        _accounts.SetAccounts(_account, imap);
        var key = new MessageKey(imap.Id, "i1");
        _cache.AddMessage(new MessageSummary { Key = key }, Scope);
        await _cache.RecordOperationStateAsync([key], MessageOperationKind.DeletePermanently, OperationState.Pending, Ct);
        _service.Dispose(); // the previous process ended
        using var restarted = CreateService(_cache);

        await CompleteCycleAsync(success: true, imap.Id, restarted);
        await CompleteCycleAsync(success: true, imap.Id, restarted);

        Assert.Empty(_resolved);
        Assert.Equal(0, restarted.PendingVerificationCount);
    }

    [Fact]
    public async Task CacheFailureDuringVerification_IsNotCounted_AndRetriedOnTheNextCycle()
    {
        var cache = Substitute.For<IMailboxCache>();
        var pending = new CachedMessage(
            new MessageSummary { Key = Key("m1") },
            new LocalMessageState { LastOperationKind = MessageOperationKind.DeletePermanently, LastOperationState = OperationState.Pending });
        cache.GetAsync(Key("m1"), Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<CachedMessage?>(new IOException("database is locked")),
            _ => Task.FromResult<CachedMessage?>(pending),
            _ => Task.FromResult<CachedMessage?>(pending));
        cache.QueryAsync(Arg.Any<MessageQuery>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<CachedMessage>>([]));
        _service.Dispose();
        using var service = CreateService(cache);
        await service.ExecuteAsync(Request("m1"), Ct);

        await CompleteCycleAsync(success: true, service: service);
        Assert.Equal(1, service.PendingVerificationCount);
        await CompleteCycleAsync(success: true, service: service);
        Assert.Empty(_resolved);
        await CompleteCycleAsync(success: true, service: service);

        Assert.Equal(OperationState.Failed, Assert.Single(_resolved).Outcome.State);
        await cache.Received(1).RecordOperationStateAsync(
            Arg.Is<IReadOnlyList<MessageKey>>(k => k.Single() == Key("m1")), MessageOperationKind.DeletePermanently, OperationState.Failed, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ThrowingResolvedHandler_DoesNotStopVerification()
    {
        _service.PendingOperationResolved += (_, _) => throw new InvalidOperationException("handler bug");
        await DeleteAsync("m1");
        await DeleteAsync("m2");

        await ApplyListingAsync();
        await CompleteCycleAsync(success: true);

        Assert.Equal(2, _resolved.Count);
        Assert.Equal(0, _service.PendingVerificationCount);
    }

    [Fact]
    public async Task AfterDispose_CyclesAreIgnored()
    {
        await DeleteAsync("m1");
        _service.Dispose();

        await ApplyListingAsync("m2");
        _sync.SyncCompleted += Raise.EventWith(_sync, new SyncCompletedEventArgs { AccountId = _account.Id, Success = true });
        await _service.WhenPendingVerificationIdleAsync();

        Assert.Empty(_resolved);
        Assert.DoesNotContain(_cache.OperationRecords, r => r.State == OperationState.Confirmed);
    }

    private MessageOperationService CreateService(IMailboxCache cache)
    {
        var service = new MessageOperationService(_accounts, _providers, cache, _sync, NullLogger<MessageOperationService>.Instance);
        service.PendingOperationResolved += (_, e) =>
        {
            lock (_resolved)
            {
                _resolved.Add(e);
            }
        };
        return service;
    }

    private Task<MessageOperationResult> DeleteAsync(string id) => _service.ExecuteAsync(Request(id), Ct);

    private async Task CompleteCycleAsync(bool success, AccountId? accountId = null, MessageOperationService? service = null)
    {
        _sync.SyncCompleted += Raise.EventWith(_sync, new SyncCompletedEventArgs { AccountId = accountId ?? _account.Id, Success = success });
        await (service ?? _service).WhenPendingVerificationIdleAsync();
    }

    /// <summary>A complete listing of the account's inbox containing only <paramref name="ids"/>.</summary>
    private Task<SyncApplyResult> ApplyListingAsync(params string[] ids) =>
        _cache.ApplySyncResultAsync(_account.Id, Scope, new SyncResult { Kind = SyncResultKind.CompleteSnapshot, CompleteIdSet = ids }, Ct);

    private MessageKey Key(string id) => new(_account.Id, id);

    private MessageOperationRequest Request(string id) => new()
    {
        OperationId = Guid.NewGuid(),
        AccountId = _account.Id,
        Kind = MessageOperationKind.DeletePermanently,
        Messages = [Key(id)],
    };

    private static AccountSettings Pop3Account() => new()
    {
        Id = AccountId.New(),
        DisplayName = "POP3",
        Protocol = MailProtocol.Pop3,
        AccessMode = AccessMode.Manage,
        EmailAddress = "user@example.com",
        Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
    };
}
