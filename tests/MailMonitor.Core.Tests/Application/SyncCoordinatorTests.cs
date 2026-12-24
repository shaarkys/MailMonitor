using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Providers;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Tests.Application.Fakes;
using MailMonitor.Providers.Mock;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MailMonitor.Core.Tests.Application;

public sealed class SyncCoordinatorTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeAccountService _accounts;
    private readonly InMemoryMailboxCache _cache = new();
    private readonly FakeProviderRegistry _providers = new();
    private readonly FakeTimeProvider _time = new(Start);
    private readonly TimerRecordingTimeProvider _timers;
    private readonly List<SyncCompletedEventArgs> _completed = [];
    private readonly List<AccountRuntimeStatus> _statusEvents = [];
    private readonly Lock _eventsGate = new();
    private SyncCoordinator? _coordinator;

    public SyncCoordinatorTests()
    {
        _accounts = new FakeAccountService(_store);
        _timers = new TimerRecordingTimeProvider(_time);
    }

    private SyncCoordinator Coordinator => _coordinator ??= CreateCoordinator(_providers);

    private IReadOnlyList<SyncCompletedEventArgs> Completed
    {
        get { lock (_eventsGate) { return [.. _completed]; } }
    }

    private IReadOnlyList<AccountRuntimeStatus> StatusEvents
    {
        get { lock (_eventsGate) { return [.. _statusEvents]; } }
    }

    public void Dispose() => _coordinator?.Dispose();

    [Fact]
    public async Task Refresh_RunsCycle_PersistsStatus_AndSchedulesNextRunAfterPollInterval()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1", "m1", "m2"));

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var completed = Assert.Single(Completed);
        Assert.True(completed.Success);
        Assert.True(completed.WasInitialSync);
        Assert.Equal(2, completed.NewlyDiscovered.Count);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Idle, status.State);
        Assert.Equal(AuthenticationStatus.Valid, status.Authentication);
        Assert.Equal(Start, status.LastAttemptUtc);
        Assert.Equal(Start, status.LastSuccessUtc);
        Assert.Equal(Start + account.PollInterval, status.NextScheduledUtc);
        Assert.Null(status.LastError);
        Assert.Contains(StatusEvents, s => s.State == AccountConnectionState.Synchronizing);
        Assert.Equal("c1", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
        Assert.Equal(0, _providers.OpenLeases);

        var request = Assert.Single(_providers.For(account.Id).SyncRequests);
        Assert.Null(request.FolderId);
        Assert.Null(request.Cursor);
        Assert.Equal(500, request.InitialMessageLimit);
    }

    [Fact]
    public async Task SecondCycle_IsIncremental_AndNotInitial()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1", "m1"));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        provider.SyncHandler = (request, _) => Task.FromResult(new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            Upserts = [Summary(account.Id, "m2")],
            NextCursor = "c2",
        });
        _time.Advance(TimeSpan.FromMinutes(5));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal("c1", provider.SyncRequests[1].Cursor);
        var second = Completed[1];
        Assert.False(second.WasInitialSync);
        Assert.Equal([new MessageKey(account.Id, "m2")], second.NewlyDiscovered);
    }

    [Fact]
    public async Task OnlyMessagesDiscoveredAfterTheInitialListing_AreMarkedNew()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1", "m1"));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        provider.SyncHandler = (_, _) => Task.FromResult(new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            Upserts = [Summary(account.Id, "m2"), Summary(account.Id, "m3") with { IsRead = true }],
            NextCursor = "c2",
        });
        _time.Advance(TimeSpan.FromMinutes(5));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var ct = TestContext.Current.CancellationToken;
        Assert.False((await _cache.GetAsync(new MessageKey(account.Id, "m1"), ct))!.Local.IsNew);
        Assert.True((await _cache.GetAsync(new MessageKey(account.Id, "m2"), ct))!.Local.IsNew);

        // A message another client already read is not new.
        Assert.False((await _cache.GetAsync(new MessageKey(account.Id, "m3"), ct))!.Local.IsNew);
    }

    [Fact]
    public async Task MonitoredFolders_AreSynchronizedAsSeparateScopes()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["inbox-id", "news", "news"] });
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (request, _) => Task.FromResult(Snapshot(account.Id, "c-" + request.FolderId, request.FolderId + "-1"));

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(["inbox-id", "news"], provider.SyncRequests.Select(r => r.FolderId));
        Assert.Equal("c-news", _cache.PeekCursor(account.Id, "news"));
        Assert.Equal(2, Assert.Single(Completed).NewlyDiscovered.Count);
    }

    [Fact]
    public async Task InvalidCursor_TriggersExactlyOneControlledFullResync()
    {
        var account = AddAccount();
        _cache.SetCursor(account.Id, SyncCoordinator.InboxScopeId, "stale");
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (request, _) => Task.FromResult(request.Cursor == "stale"
            ? new SyncResult { Kind = SyncResultKind.CursorInvalid }
            : Snapshot(account.Id, "fresh", "m1"));

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(["stale", null], provider.SyncRequests.Select(r => r.Cursor));
        Assert.Equal("fresh", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
        Assert.Contains(_cache.Applied, a => a.Result.Kind == SyncResultKind.CursorInvalid);
        var completed = Assert.Single(Completed);
        Assert.True(completed.Success);

        // A resync after an invalid cursor is a new initial listing: re-keyed messages (e.g. after an
        // IMAP UIDVALIDITY change) must not be announced as new mail.
        Assert.True(completed.WasInitialSync);
        Assert.Contains(completed.DiscoveredByInitialSync, k => k.ProviderMessageId == "m1");
    }

    [Fact]
    public async Task InvalidCursor_ResyncInterruptedAfterFirstPage_StaysInitialInTheNextCycle()
    {
        var account = AddAccount();
        _cache.SetCursor(account.Id, SyncCoordinator.InboxScopeId, "stale");
        var provider = _providers.For(account.Id);
        var cycle = 0;
        provider.SyncHandler = (request, _) =>
        {
            if (request.Cursor == "stale")
            {
                return Task.FromResult(new SyncResult { Kind = SyncResultKind.CursorInvalid });
            }

            if (request.Cursor is null)
            {
                // First resync page; more pages follow.
                return Task.FromResult(Snapshot(account.Id, "page2", "m1") with { Kind = SyncResultKind.Partial, HasMore = true });
            }

            if (cycle++ == 0)
            {
                throw new MailProviderException(ProviderErrorCategory.Network, "connection reset");
            }

            return Task.FromResult(Snapshot(account.Id, "done", "m2"));
        };

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, Completed.Count);
        Assert.False(Completed[0].Success);
        Assert.Contains(Completed[0].DiscoveredByInitialSync, k => k.ProviderMessageId == "m1");
        Assert.True(Completed[1].Success);

        // The second cycle continues the interrupted resync; its discoveries are still "initial".
        Assert.Contains(Completed[1].DiscoveredByInitialSync, k => k.ProviderMessageId == "m2");
    }

    [Fact]
    public async Task InvalidCursorAgainAfterFullResync_FailsInsteadOfLooping()
    {
        var account = AddAccount();
        _cache.SetCursor(account.Id, SyncCoordinator.InboxScopeId, "stale");
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => Task.FromResult(new SyncResult { Kind = SyncResultKind.CursorInvalid });

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.SyncRequests.Count);
        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.StartsWith("Protocol:", status.LastError, StringComparison.Ordinal);
        Assert.False(Assert.Single(Completed).Success);
    }

    [Fact]
    public async Task HasMore_FollowsNextCursorUntilDone()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (request, _) => Task.FromResult(request.Cursor switch
        {
            null => new SyncResult { Kind = SyncResultKind.Partial, Upserts = [Summary(account.Id, "m1")], NextCursor = "p1", HasMore = true },
            "p1" => new SyncResult { Kind = SyncResultKind.Incremental, Upserts = [Summary(account.Id, "m2")], NextCursor = "p2", HasMore = true },
            _ => new SyncResult { Kind = SyncResultKind.Incremental, Upserts = [Summary(account.Id, "m3")], NextCursor = "done" },
        });

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal([null, "p1", "p2"], provider.SyncRequests.Select(r => r.Cursor));
        Assert.Equal(3, Assert.Single(Completed).NewlyDiscovered.Count);
        Assert.Equal("done", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
    }

    [Fact]
    public async Task EndlessPaging_IsBoundedPerCycle()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        var page = 0;
        provider.SyncHandler = (_, _) => Task.FromResult(new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            NextCursor = "p" + Interlocked.Increment(ref page),
            HasMore = true,
        });

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(SyncCoordinator.MaxPagesPerScope, provider.SyncRequests.Count);
        Assert.True(Assert.Single(Completed).Success);
    }

    [Fact]
    public async Task HasMoreWithoutNewCursor_IsAProtocolError()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (request, _) =>
            Task.FromResult(new SyncResult { Kind = SyncResultKind.Incremental, NextCursor = request.Cursor, HasMore = true });
        _cache.SetCursor(account.Id, SyncCoordinator.InboxScopeId, "same");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Single(_providers.For(account.Id).SyncRequests);
        Assert.StartsWith("Protocol:", (await LastStatusAsync(account.Id)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransientErrors_BackOffExponentiallyWithJitter_AndHonourRetryAfter()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Connection reset.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        var first = await LastStatusAsync(account.Id);
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        var second = await LastStatusAsync(account.Id);

        provider.SyncHandler = (_, _) => throw new MailProviderException(
            ProviderErrorCategory.Throttled, "Too many requests.", retryAfter: TimeSpan.FromMinutes(10));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        var third = await LastStatusAsync(account.Id);

        // Jitter is fixed at 0.5: 30 s * 2^(n-1) * 0.5.
        Assert.Equal(AccountConnectionState.Error, first.State);
        Assert.Equal(1, first.ConsecutiveFailures);
        Assert.Equal(Start + TimeSpan.FromSeconds(15), first.NextScheduledUtc);
        Assert.Equal("Network: Connection reset.", first.LastError);
        Assert.Equal(2, second.ConsecutiveFailures);
        Assert.Equal(Start + TimeSpan.FromSeconds(30), second.NextScheduledUtc);
        Assert.Equal(Start + TimeSpan.FromMinutes(10), third.NextScheduledUtc);
        Assert.Equal(AuthenticationStatus.Unknown, third.Authentication);
        Assert.All(Completed, c => Assert.False(c.Success));
    }

    [Fact]
    public async Task SuccessAfterFailures_ResetsFailureCounterAndError()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Down.");
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.LastError);
        Assert.Equal(AccountConnectionState.Idle, status.State);
    }

    [Theory]
    [InlineData(ProviderErrorCategory.AuthenticationFailed, AuthenticationStatus.InteractionRequired)]
    [InlineData(ProviderErrorCategory.PolicyBlocked, AuthenticationStatus.BlockedByPolicy)]
    [InlineData(ProviderErrorCategory.CredentialStoreUnavailable, AuthenticationStatus.CredentialStoreUnavailable)]
    [InlineData(ProviderErrorCategory.TlsFailure, AuthenticationStatus.Unknown)]
    [InlineData(ProviderErrorCategory.Configuration, AuthenticationStatus.Unknown)]
    public async Task NonRetryableErrors_SetStatus_AndBackOffForALongTime(ProviderErrorCategory category, AuthenticationStatus expected)
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => throw new MailProviderException(category, "Rejected.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.Equal(expected, status.Authentication);
        Assert.Equal(Start + TimeSpan.FromMinutes(30), status.NextScheduledUtc);
        Assert.StartsWith(category + ":", status.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonRetryableError_UsesPollIntervalWhenLongerThanThirtyMinutes()
    {
        var account = AddAccount(a => a with { PollInterval = TimeSpan.FromHours(2) });
        _providers.For(account.Id).SyncHandler = (_, _) => throw new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "Bad password.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(Start + TimeSpan.FromHours(2), (await LastStatusAsync(account.Id)).NextScheduledUtc);
    }

    [Fact]
    public async Task SecretStoreFailure_IsReportedAsCredentialStoreUnavailable()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => throw new SecretStoreException("locked");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(AuthenticationStatus.CredentialStoreUnavailable, (await LastStatusAsync(account.Id)).Authentication);
    }

    [Fact]
    public async Task UnexpectedException_IsSanitized_AndBacksOff()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => throw new InvalidOperationException("server said: password=hunter2");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.Equal("Unknown: Unexpected error (InvalidOperationException).", status.LastError);
        Assert.DoesNotContain("hunter2", status.LastError, StringComparison.Ordinal);
        Assert.Equal(Start + TimeSpan.FromSeconds(15), status.NextScheduledUtc);
    }

    [Fact]
    public async Task MissingProviderFactory_IsAConfigurationError()
    {
        var account = AddAccount();
        _providers.GetProviderFailure = new MailProviderException(ProviderErrorCategory.Configuration, "No provider.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.StartsWith("Configuration:", (await LastStatusAsync(account.Id)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessagesAppliedBeforeAFailure_AreStillReported()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["a", "b"] });
        _providers.For(account.Id).SyncHandler = (request, _) => request.FolderId == "a"
            ? Task.FromResult(Snapshot(account.Id, "ca", "m1"))
            : throw new MailProviderException(ProviderErrorCategory.Network, "Down.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var completed = Assert.Single(Completed);
        Assert.False(completed.Success);
        Assert.Equal([new MessageKey(account.Id, "m1")], completed.NewlyDiscovered);
        Assert.Equal("Network: Down.", completed.Error);
    }

    [Fact]
    public async Task MissingSelectedFolder_IsSkippedAndNamed_UntilItIsBack()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["gone", "a"] });
        var exists = false;
        _providers.For(account.Id).SyncHandler = (request, _) => request.FolderId == "a" || exists
            ? Task.FromResult(Snapshot(account.Id, "c-" + request.FolderId, "m-" + request.FolderId))
            : throw new MailProviderException(ProviderErrorCategory.NotFound, "No such folder.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var completed = Assert.Single(Completed);
        Assert.True(completed.Success);
        Assert.Equal([new MessageKey(account.Id, "m-a")], completed.NewlyDiscovered);
        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Idle, status.State);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.True(SyncCoordinator.HasMissingFolders(status));

        exists = true;
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        status = await LastStatusAsync(account.Id);
        Assert.Null(status.LastError);
        Assert.False(SyncCoordinator.HasMissingFolders(status));
    }

    [Theory]
    [InlineData(ProviderErrorCategory.NotFound, "x", "y")] // nothing left to check
    [InlineData(ProviderErrorCategory.Network, "x", "a")]
    [InlineData(ProviderErrorCategory.Protocol, "x", "a")]
    [InlineData(ProviderErrorCategory.AuthenticationFailed, "x", "a")]
    public async Task OtherFolderFailures_StillFailTheCheck(ProviderErrorCategory category, string first, string second)
    {
        var account = AddAccount(a => a with { MonitoredFolders = [first, second] });
        _providers.For(account.Id).SyncHandler = (request, _) => request.FolderId == "a"
            ? Task.FromResult(Snapshot(account.Id, "ca", "m1"))
            : throw new MailProviderException(category, "No.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.False(Assert.Single(Completed).Success);
        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.False(SyncCoordinator.HasMissingFolders(status));
    }

    [Fact]
    public async Task Push_WaitsOnAFolderThatExists()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["gone", "a"] });
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        provider.SyncHandler = (request, _) => request.FolderId == "a"
            ? Task.FromResult(Snapshot(account.Id, "ca", "m1"))
            : throw new MailProviderException(ProviderErrorCategory.NotFound, "No such folder.");
        var pushed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.PushHandler = async (folderId, _, ct) =>
        {
            pushed.TrySetResult(folderId);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return false;
        };

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal("a", await pushed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task InitialListingInterruptedByAFailure_IsStillReportedAsInitial()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["a", "b"] });
        _providers.For(account.Id).SyncHandler = (request, _) => request.FolderId == "a"
            ? Task.FromResult(Snapshot(account.Id, "ca", "old-a"))
            : throw new MailProviderException(ProviderErrorCategory.Network, "Down.");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var completed = Assert.Single(Completed);
        Assert.False(completed.Success);
        Assert.True(completed.WasInitialSync);
        Assert.Equal([new MessageKey(account.Id, "old-a")], completed.DiscoveredByInitialSync);
    }

    [Fact]
    public async Task PagedInitialListing_StaysInitialAcrossAFailedPageAndTheNextCycle()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        var failSecondPage = true;
        provider.SyncHandler = (request, _) => request.Cursor switch
        {
            null => Task.FromResult(new SyncResult { Kind = SyncResultKind.Partial, Upserts = [Summary(account.Id, "m1")], NextCursor = "p1", HasMore = true }),
            "p1" when failSecondPage => throw new MailProviderException(ProviderErrorCategory.Network, "Down."),
            "p1" => Task.FromResult(new SyncResult { Kind = SyncResultKind.Partial, Upserts = [Summary(account.Id, "m2")], NextCursor = "done" }),
            _ => Task.FromResult(new SyncResult { Kind = SyncResultKind.Incremental, Upserts = [Summary(account.Id, "m3")], NextCursor = "later" }),
        };

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        failSecondPage = false;
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal([null, "p1", "p1", "done"], provider.SyncRequests.Select(r => r.Cursor));
        Assert.Equal([new MessageKey(account.Id, "m1")], Completed[0].DiscoveredByInitialSync);
        Assert.True(Completed[1].WasInitialSync);
        Assert.Equal([new MessageKey(account.Id, "m2")], Completed[1].DiscoveredByInitialSync);
        Assert.False(Completed[2].WasInitialSync);
        Assert.Empty(Completed[2].DiscoveredByInitialSync);
        Assert.Equal([new MessageKey(account.Id, "m3")], Completed[2].NewlyDiscovered);
        Assert.Equal("later", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
    }

    [Fact]
    public async Task FolderAddedLater_IsInitial_WhileExistingScopesReportNewMail()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["a"] });
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (request, _) => Task.FromResult(request.Cursor is null
            ? Snapshot(account.Id, "c-" + request.FolderId, "old-" + request.FolderId)
            : new SyncResult { Kind = SyncResultKind.Incremental, Upserts = [Summary(account.Id, "new-" + request.FolderId)], NextCursor = request.Cursor });
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        _accounts.SetAccounts(account with { MonitoredFolders = ["a", "b"] });
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var second = Completed[1];
        Assert.True(second.WasInitialSync);
        Assert.Equal([new MessageKey(account.Id, "new-a"), new MessageKey(account.Id, "old-b")], second.NewlyDiscovered);
        Assert.Equal([new MessageKey(account.Id, "old-b")], second.DiscoveredByInitialSync);
    }

    [Fact]
    public async Task ProviderWithoutCursor_IsInitialOnlyOnce()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (request, _) => Task.FromResult(new SyncResult
        {
            Kind = SyncResultKind.Partial,
            Upserts = [Summary(account.Id, "m" + provider.SyncRequests.Count)],
            NextCursor = null,
        });

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.All(provider.SyncRequests, r => Assert.Null(r.Cursor));
        Assert.True(Completed[0].WasInitialSync);
        Assert.False(Completed[1].WasInitialSync);
        Assert.Empty(Completed[1].DiscoveredByInitialSync);
    }

    [Fact]
    public async Task CancelledCycle_ReportsMessagesCommittedBeforeTheCancellation()
    {
        var account = AddAccount(a => a with { MonitoredFolders = ["a", "b"] });
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        var reports = new List<SyncCycleReport>();
        var processor = Substitute.For<ISyncCycleProcessor>();
        processor.ProcessCycleAsync(Arg.Do<SyncCycleReport>(r => { lock (reports) { reports.Add(r); } }), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        using var registration = Coordinator.AddCycleProcessor(processor);
        using var cancellation = new CancellationTokenSource();
        _providers.For(account.Id).SyncHandler = async (request, ct) =>
        {
            if (request.FolderId == "a")
            {
                return new SyncResult { Kind = SyncResultKind.Incremental, Upserts = [Summary(account.Id, "m1")], NextCursor = "c2" };
            }

            await cancellation.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("unreachable");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Coordinator.RefreshAsync(account.Id, cancellation.Token));

        var cancelled = Completed[^1];
        Assert.False(cancelled.Success);
        Assert.Null(cancelled.Error);
        Assert.Equal([new MessageKey(account.Id, "m1")], cancelled.NewlyDiscovered);
        Assert.Empty(cancelled.DiscoveredByInitialSync);
        Assert.NotEqual(AccountConnectionState.Synchronizing, (await LastStatusAsync(account.Id)).State);

        // Cycle processors (rules) get the committed messages as a failed report, so they can defer server actions.
        var report = Assert.Single(reports);
        Assert.False(report.Success);
        Assert.Equal([new MessageKey(account.Id, "m1")], report.NewlyDiscovered);
    }

    [Fact]
    public async Task HugeRetryAfter_IsClamped_AndDoesNotOverflow()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => throw new MailProviderException(
            ProviderErrorCategory.Throttled, "Slow down.", retryAfter: TimeSpan.MaxValue);

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.Equal(Start + SyncCoordinator.MaxServerRetryDelay, status.NextScheduledUtc);
    }

    [Theory]
    [InlineData("Network: Connection reset.", true, ProviderErrorCategory.Network, "Connection reset.")]
    [InlineData("AuthenticationFailed: Bad: password", true, ProviderErrorCategory.AuthenticationFailed, "Bad: password")]
    [InlineData("5: numeric", false, ProviderErrorCategory.Unknown, "")]
    [InlineData("NoSuchCategory: x", false, ProviderErrorCategory.Unknown, "")]
    [InlineData("no separator", false, ProviderErrorCategory.Unknown, "")]
    [InlineData("", false, ProviderErrorCategory.Unknown, "")]
    [InlineData(null, false, ProviderErrorCategory.Unknown, "")]
    public void LastError_CanBeParsedBackIntoCategoryAndDetail(string? text, bool parsed, ProviderErrorCategory category, string detail)
    {
        Assert.Equal(parsed, SyncCoordinator.TryParseLastError(text, out var actualCategory, out var actualDetail));
        Assert.Equal(category, actualCategory);
        Assert.Equal(detail, actualDetail);
    }

    [Fact]
    public void FormattedLastError_RoundTrips()
    {
        var formatted = SyncCoordinator.FormatLastError(ProviderErrorCategory.TlsFailure, "Certificate rejected.");

        Assert.True(SyncCoordinator.TryParseLastError(formatted, out var category, out var detail));
        Assert.Equal(ProviderErrorCategory.TlsFailure, category);
        Assert.Equal("Certificate rejected.", detail);
    }

    [Fact]
    public void AddClamped_SaturatesInsteadOfOverflowing()
    {
        Assert.Equal(DateTimeOffset.MaxValue, SyncCoordinator.AddClamped(Start, TimeSpan.MaxValue));
        Assert.Equal(Start + TimeSpan.FromMinutes(1), SyncCoordinator.AddClamped(Start, TimeSpan.FromMinutes(1)));
        Assert.Equal(Start, SyncCoordinator.AddClamped(Start, TimeSpan.FromMinutes(-1)));
    }

    [Fact]
    public async Task PersistedBackoff_IsKeptAcrossRestarts()
    {
        var account = AddAccount();
        var retryAt = Start + TimeSpan.FromMinutes(25);
        await _cache.SetStatusAsync(new AccountRuntimeStatus
        {
            AccountId = account.Id,
            State = AccountConnectionState.Error,
            LastAttemptUtc = Start - TimeSpan.FromMinutes(5),
            NextScheduledUtc = retryAt,
            ConsecutiveFailures = 1,
            LastError = "AuthenticationFailed: Rejected.",
        }, TestContext.Current.CancellationToken);

        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(retryAt, status.NextScheduledUtc);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.Equal(1, status.ConsecutiveFailures);
    }

    [Fact]
    public async Task PersistedSchedule_FarInTheFuture_IsCappedAfterAClockJump()
    {
        var account = AddAccount();
        await _cache.SetStatusAsync(new AccountRuntimeStatus
        {
            AccountId = account.Id,
            LastAttemptUtc = Start + TimeSpan.FromDays(30),
            NextScheduledUtc = Start + TimeSpan.FromDays(30),
            ConsecutiveFailures = 1,
        }, TestContext.Current.CancellationToken);

        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);

        var next = (await LastStatusAsync(account.Id)).NextScheduledUtc;
        Assert.NotNull(next);
        Assert.True(next <= Start + SyncCoordinator.MaxServerRetryDelay, $"Scheduled at {next}.");
    }

    [Fact]
    public async Task RemovedAccount_DataCommittedByARunningCycle_IsDeletedAfterTheWorkerStops()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SyncHandler = async (_, _) =>
        {
            entered.TrySetResult();

            // The provider ignores cancellation, like a server round trip that is already in flight.
            await release.Task;
            return Snapshot(account.Id, "c1", "m1");
        };

        var refresh = Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        // The account service deleted the account and its data; now the coordinator reloads.
        _accounts.SetAccounts();
        await _cache.DeleteAccountDataAsync(account.Id, TestContext.Current.CancellationToken);
        var reload = Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        release.SetResult();
        await reload;
        try
        {
            await refresh;
        }
        catch (OperationCanceledException)
        {
            // Acceptable: the cycle may observe the worker's cancellation.
        }

        Assert.Equal(0, _cache.MessageCount);
        Assert.Null(_cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
        Assert.Null(await _cache.GetStatusAsync(account.Id, TestContext.Current.CancellationToken));
        Assert.Contains(account.Id, _providers.Released);
    }

    [Fact]
    public void Backoff_IsCappedAndFloored()
    {
        Assert.Equal(SyncCoordinator.BackoffCap, SyncCoordinator.ComputeBackoff(50, 1.0));
        Assert.Equal(SyncCoordinator.MinimumRetryDelay, SyncCoordinator.ComputeBackoff(3, 0.0));
        Assert.Equal(TimeSpan.FromSeconds(30), SyncCoordinator.ComputeBackoff(1, 1.0));
        Assert.Equal(TimeSpan.FromSeconds(120), SyncCoordinator.ComputeBackoff(3, 1.0));
    }

    [Fact]
    public void LastError_IsSanitizedAndBounded()
    {
        var formatted = SyncCoordinator.FormatLastError(ProviderErrorCategory.Protocol, "line1\r\nline2\0" + new string('x', 1000));

        Assert.StartsWith("Protocol: line1line2", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', formatted);
        Assert.True(formatted.Length < 400);
    }

    [Fact]
    public async Task ConcurrentRefreshesOfOneAccount_NeverOverlap()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SyncHandler = async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return Snapshot(account.Id, "c1");
        };

        var first = Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        var second = Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        await TestWait.UntilAsync(() => provider.SyncRequests.Count == 1, "first cycle started");
        await TestWait.SettleAsync();

        Assert.Single(provider.SyncRequests);
        Assert.False(second.IsCompleted);

        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, provider.SyncRequests.Count);
        Assert.Equal(1, provider.MaxConcurrentSyncs);
        Assert.Equal(2, Completed.Count);
    }

    [Fact]
    public async Task GlobalConcurrency_IsBoundedByMaxConcurrentSyncs()
    {
        _store.Current = _store.Current with { General = new GeneralSettings { MaxConcurrentSyncs = 2 } };
        var accounts = Enumerable.Range(0, 5).Select(i => TestAccounts.Mock($"A{i}")).ToArray();
        _accounts.SetAccounts(accounts);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;
        var started = 0;
        _providers.Factory = settings => new FakeMailProvider(settings.Id)
        {
            SyncHandler = async (_, ct) =>
            {
                Interlocked.Increment(ref started);
                var now = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, now);
                try
                {
                    await gate.Task.WaitAsync(ct);
                    return Snapshot(settings.Id, "c1");
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
        };

        var refresh = Coordinator.RefreshAsync(null, TestContext.Current.CancellationToken);
        await TestWait.UntilAsync(() => Volatile.Read(ref started) == 2, "two cycles started");
        await TestWait.SettleAsync();

        Assert.Equal(2, Volatile.Read(ref started));

        gate.SetResult();
        await refresh;

        Assert.Equal(5, Volatile.Read(ref started));
        Assert.Equal(2, Volatile.Read(ref maxActive));
        Assert.Equal(5, Completed.Count);
    }

    [Fact]
    public async Task Refresh_WorksWhilePaused_AndKeepsPausedState()
    {
        var account = AddAccount();
        _providers.For(account.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1", "m1"));
        Coordinator.Pause();

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.True(Coordinator.IsPaused);
        Assert.Single(_providers.For(account.Id).SyncRequests);
        Assert.Equal(AccountConnectionState.Paused, (await LastStatusAsync(account.Id)).State);
        Assert.True(Assert.Single(Completed).Success);
    }

    [Fact]
    public async Task BackgroundLoop_RunsOnSchedule_PausesAndResumes()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "first scheduled cycle");

            // Advance only once the worker waits on the fake clock for the next poll; advancing earlier made the
            // worker start its delay on the already advanced clock and wait another full interval.
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + account.PollInterval), "worker waiting for the next poll");
            _time.Advance(account.PollInterval);
            await TestWait.UntilAsync(() => Completed.Count == 2, "cycle after poll interval");

            Coordinator.Pause();
            await TestWait.UntilAsync(() => StatusEvents.Any(s => s.State == AccountConnectionState.Paused), "paused status");
            _time.Advance(TimeSpan.FromMinutes(20));
            await TestWait.SettleAsync();
            Assert.Equal(2, provider.SyncRequests.Count);

            Coordinator.Resume();
            await TestWait.UntilAsync(() => Completed.Count == 3, "cycle after resume");
            Assert.False(Coordinator.IsPaused);
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_RetriesAfterBackoff()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        var calls = 0;
        provider.SyncHandler = (_, _) => Interlocked.Increment(ref calls) == 1
            ? throw new MailProviderException(ProviderErrorCategory.Network, "Down.")
            : Task.FromResult(Snapshot(account.Id, "c1"));

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "failed cycle");
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + TimeSpan.FromSeconds(15)), "worker waiting for the backoff");
            _time.Advance(TimeSpan.FromSeconds(14));
            await TestWait.SettleAsync();
            Assert.Single(provider.SyncRequests);

            _time.Advance(TimeSpan.FromSeconds(1));
            await TestWait.UntilAsync(() => Completed.Count == 2, "retry after backoff");
            Assert.True(Completed[1].Success);
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_WithPush_RunsCycleAsSoonAsTheServerReportsChanges()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));
        var firstPush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var maxWaits = new List<TimeSpan>();
        provider.PushHandler = async (folderId, maxWait, ct) =>
        {
            lock (maxWaits)
            {
                maxWaits.Add(maxWait);
            }

            if (maxWaits.Count == 1)
            {
                return await firstPush.Task.WaitAsync(ct);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return false;
        };

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "first scheduled cycle");
            await TestWait.UntilAsync(() => maxWaits.Count == 1, "worker waiting for push");
            Assert.Equal(account.PollInterval, maxWaits[0]);

            firstPush.SetResult(true);

            // Push-triggered cycles are coalesced: at least PushCoalesceInterval after the previous attempt.
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + SyncCoordinator.PushCoalesceInterval), "coalescing delay");
            await TestWait.SettleAsync();
            Assert.Single(provider.SyncRequests);
            _time.Advance(SyncCoordinator.PushCoalesceInterval);

            await TestWait.UntilAsync(() => Completed.Count == 2, "cycle triggered by push");
            Assert.True(_time.GetUtcNow() < Start + account.PollInterval);
            await TestWait.UntilAsync(() => provider.PushWaits == 2, "worker waiting for push again");
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_PushNotAvailable_FallsBackToThePollTimer()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));
        provider.PushHandler = (_, _, _) => Task.FromResult(false);

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "first scheduled cycle");
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + account.PollInterval), "worker waiting for the next poll");
            await TestWait.SettleAsync();
            Assert.Single(provider.SyncRequests);
            Assert.Equal(1, provider.PushWaits);

            _time.Advance(account.PollInterval);
            await TestWait.UntilAsync(() => Completed.Count == 2, "cycle after poll interval");
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_PushFailure_IsNotAnError_AndPollingContinues()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));
        provider.PushHandler = (_, _, _) => Task.FromException<bool>(new MailProviderException(ProviderErrorCategory.Network, "Push connection lost."));

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "first scheduled cycle");
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + account.PollInterval), "worker waiting for the next poll");
            _time.Advance(account.PollInterval);
            await TestWait.UntilAsync(() => Completed.Count == 2, "cycle after poll interval");

            Assert.All(Completed, c => Assert.True(c.Success));
            Assert.Equal(0, (await LastStatusAsync(account.Id)).ConsecutiveFailures);
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_AfterAFailure_KeepsBackoff_AndDoesNotWaitForPush()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        var calls = 0;
        provider.SyncHandler = (_, _) => Interlocked.Increment(ref calls) == 1
            ? throw new MailProviderException(ProviderErrorCategory.Network, "Down.")
            : Task.FromResult(Snapshot(account.Id, "c1"));
        provider.PushHandler = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return false;
        };

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => Completed.Count == 1, "failed cycle");
            await TestWait.UntilAsync(() => _timers.HasTimerDueAt(Start + TimeSpan.FromSeconds(15)), "worker waiting for the backoff");
            await TestWait.SettleAsync();
            Assert.Equal(0, provider.PushWaits);

            _time.Advance(TimeSpan.FromSeconds(15));
            await TestWait.UntilAsync(() => Completed.Count == 2, "retry after backoff");
            await TestWait.UntilAsync(() => provider.PushWaits == 1, "push used again after success");
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BackgroundLoop_PauseEndsThePushWait_AndReleasesTheProvider()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.Capabilities = ProviderCapabilities.PushNotifications;
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1"));
        var pushCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.PushHandler = async (_, _, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return false;
            }
            catch (OperationCanceledException)
            {
                pushCancelled.TrySetResult();
                throw;
            }
        };

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await TestWait.UntilAsync(() => provider.PushWaits == 1, "worker waiting for push");
            Assert.Equal(1, _providers.OpenLeases);

            Coordinator.Pause();
            await pushCancelled.Task.WaitAsync(TestWait.Timeout, TestContext.Current.CancellationToken);
            await TestWait.UntilAsync(() => StatusEvents.Any(s => s.State == AccountConnectionState.Paused), "paused status");
            await TestWait.UntilAsync(() => _providers.OpenLeases == 0, "lease released");
        }
        finally
        {
            await Coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Shutdown_CancelsRunningCycle_WithoutReportingAnError()
    {
        var account = AddAccount();
        var provider = _providers.For(account.Id);
        provider.SyncHandler = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        };

        await Coordinator.StartAsync(TestContext.Current.CancellationToken);
        await TestWait.UntilAsync(() => provider.SyncRequests.Count == 1, "cycle started");
        await Coordinator.StopAsync(CancellationToken.None);

        Assert.Empty(Completed);
        Assert.DoesNotContain(_cache.StatusHistory, s => s.State == AccountConnectionState.Error);
        Assert.Equal(0, (await LastStatusAsync(account.Id)).ConsecutiveFailures);
        Assert.Contains(account.Id, _providers.Released);
    }

    [Fact]
    public async Task Reload_StopsRemovedAndDisabledAccounts_AndStartsNewOnes()
    {
        var a = AddAccount();
        await Coordinator.RefreshAsync(null, TestContext.Current.CancellationToken);
        var b = TestAccounts.Mock("B");
        _accounts.SetAccounts(a with { IsEnabled = false }, b);

        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(_providers.For(a.Id).SyncRequests);
        Assert.Single(_providers.For(b.Id).SyncRequests);
        Assert.Contains(a.Id, _providers.Released);
        Assert.Equal(AccountConnectionState.Disabled, (await LastStatusAsync(a.Id)).State);
        Assert.Contains(StatusEvents, s => s.AccountId == a.Id && s.State == AccountConnectionState.Disabled);
    }

    [Fact]
    public async Task DisableAndEnable_KeepsTheRetryNotBeforeTimeOfTheLastFailure()
    {
        var failing = AddAccount();
        var healthy = AddAccount();
        _providers.For(failing.Id).SyncHandler = (_, _) => throw new MailProviderException(
            ProviderErrorCategory.Throttled, "Too many requests.", retryAfter: TimeSpan.FromMinutes(20));
        _providers.For(healthy.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot(healthy.Id, "c1"));
        await Coordinator.RefreshAsync(null, TestContext.Current.CancellationToken);
        var retryAt = Start + TimeSpan.FromMinutes(20);
        Assert.Equal(retryAt, (await LastStatusAsync(failing.Id)).NextScheduledUtc);

        _accounts.SetAccounts(failing with { IsEnabled = false }, healthy with { IsEnabled = false });
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);

        var disabled = await LastStatusAsync(failing.Id);
        Assert.Equal(AccountConnectionState.Disabled, disabled.State);
        Assert.Equal(retryAt, disabled.NextScheduledUtc);
        Assert.Equal(1, disabled.ConsecutiveFailures);
        Assert.Null((await LastStatusAsync(healthy.Id)).NextScheduledUtc);

        // Re-enabled after the poll interval but before Retry-After: the server's delay still applies.
        _time.Advance(TimeSpan.FromMinutes(6));
        _accounts.SetAccounts(failing, healthy);
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);

        var enabled = await LastStatusAsync(failing.Id);
        Assert.Equal(retryAt, enabled.NextScheduledUtc);
        Assert.Equal(AccountConnectionState.Error, enabled.State);
        Assert.Equal(Start + TimeSpan.FromMinutes(6), (await LastStatusAsync(healthy.Id)).NextScheduledUtc);
    }

    [Fact]
    public async Task Reload_ReleasesProviderOnlyWhenConnectionSettingsChanged()
    {
        var account = AddAccount();
        await Coordinator.RefreshAsync(null, TestContext.Current.CancellationToken);

        _accounts.SetAccounts(account with { DisplayName = "Renamed", PollInterval = TimeSpan.FromMinutes(10) });
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_providers.Released);

        _accounts.SetAccounts(account with { PresetId = MockPresets.Flaky });
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        Assert.Equal([account.Id], _providers.Released);
    }

    [Fact]
    public async Task AccountsChangedEvent_ReloadsAutomatically()
    {
        await Coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        var account = TestAccounts.Mock("Late");
        _accounts.SetAccounts(account);

        _accounts.RaiseAccountsChanged();
        await TestWait.UntilAsync(() => StatusEvents.Any(s => s.AccountId == account.Id), "worker for the new account");
        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Single(_providers.For(account.Id).SyncRequests);
    }

    [Fact]
    public async Task Refresh_UnknownOrDisabledAccount_DoesNothing()
    {
        var disabled = AddAccount(a => a with { IsEnabled = false });

        await Coordinator.RefreshAsync(disabled.Id, TestContext.Current.CancellationToken);
        await Coordinator.RefreshAsync(AccountId.New(), TestContext.Current.CancellationToken);

        Assert.Equal(0, _providers.GetProviderCalls);
        Assert.Empty(Completed);
    }

    [Fact]
    public async Task ThrowingEventHandlers_DoNotBreakSynchronization()
    {
        var account = AddAccount();
        Coordinator.SyncCompleted += (_, _) => throw new InvalidOperationException("ui bug");
        Coordinator.StatusChanged += (_, _) => throw new InvalidOperationException("ui bug");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Single(Completed);
        Assert.Equal(AccountConnectionState.Idle, (await LastStatusAsync(account.Id)).State);
    }

    [Fact]
    public async Task CacheFailure_IsReportedAsCycleError()
    {
        var account = AddAccount();
        _cache.ApplyFailure = (_, _, _) => new IOException("disk full");

        await Coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await LastStatusAsync(account.Id);
        Assert.Equal(AccountConnectionState.Error, status.State);
        Assert.Equal("Unknown: Unexpected error (IOException).", status.LastError);
    }

    [Fact]
    public async Task EndToEnd_WithMockProvider_ReportsInitialSyncThenNewArrivals()
    {
        var registry = new MailProviderRegistry([new MockMailProviderFactory(_time)], NullLogger<MailProviderRegistry>.Instance);
        await using var _ = registry;
        using var coordinator = CreateCoordinator(registry);
        var account = AddAccount();

        await coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        _time.Advance(MockMailboxArrivalInterval);
        await coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(2, Completed.Count);
        Assert.True(Completed[0].WasInitialSync);
        Assert.True(Completed[0].NewlyDiscovered.Count > 10);
        Assert.False(Completed[1].WasInitialSync);
        Assert.Single(Completed[1].NewlyDiscovered);
        Assert.StartsWith("mock:v", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId), StringComparison.Ordinal);
    }

    private static readonly TimeSpan MockMailboxArrivalInterval = TimeSpan.FromMinutes(7);

    private static MessageSummary Summary(AccountId accountId, string id) => new()
    {
        Key = new MessageKey(accountId, id),
        Subject = "Subject " + id,
        ReceivedUtc = Start,
        IsRead = false,
    };

    private static SyncResult Snapshot(AccountId accountId, string cursor, params string[] ids) => new()
    {
        Kind = SyncResultKind.CompleteSnapshot,
        Upserts = [.. ids.Select(id => Summary(accountId, id))],
        CompleteIdSet = ids,
        NextCursor = cursor,
    };

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private SyncCoordinator CreateCoordinator(IMailProviderRegistry registry)
    {
        var coordinator = new SyncCoordinator(_accounts, _store, _cache, registry, _timers, NullLogger<SyncCoordinator>.Instance, jitter: () => 0.5);
        coordinator.SyncCompleted += (_, e) =>
        {
            lock (_eventsGate)
            {
                _completed.Add(e);
            }
        };
        coordinator.StatusChanged += (_, e) =>
        {
            lock (_eventsGate)
            {
                _statusEvents.Add(e.Status);
            }
        };
        return coordinator;
    }

    private AccountSettings AddAccount(Func<AccountSettings, AccountSettings>? customize = null)
    {
        var account = TestAccounts.Mock();
        account = customize?.Invoke(account) ?? account;
        _accounts.SetAccounts([.. _store.Current.Accounts, account]);
        return account;
    }

    private async Task<AccountRuntimeStatus> LastStatusAsync(AccountId accountId)
    {
        var status = await _cache.GetStatusAsync(accountId, TestContext.Current.CancellationToken);
        Assert.NotNull(status);
        return status;
    }
}
