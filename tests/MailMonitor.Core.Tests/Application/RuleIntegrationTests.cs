using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Notifications;
using MailMonitor.Application.Operations;
using MailMonitor.Application.Rules;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;
using static MailMonitor.Core.Tests.Application.RuleProcessingServiceTests;

namespace MailMonitor.Core.Tests.Application;

/// <summary>Rules wired to the real sync coordinator and notification coordinator.</summary>
public sealed class RuleIntegrationTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeAccountService _accounts;
    private readonly InMemoryMailboxCache _cache = new();
    private readonly InMemoryRuleStore _ruleStore;
    private readonly FakeProviderRegistry _providers = new() { DefaultCapabilities = ManageCapabilities };
    private readonly FakeTimeProvider _time = new(Start);
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly List<NotificationContent> _shown = [];
    private readonly AccountSettings _account;
    private readonly SyncCoordinator _sync;
    private readonly MessageOperationService _operations;
    private readonly RuleProcessingService _rules;
    private readonly NotificationCoordinator _notifier;

    public RuleIntegrationTests()
    {
        _accounts = new FakeAccountService(_store);
        _ruleStore = new InMemoryRuleStore(_cache);
        _account = TestAccounts.Mock("Work", AccessMode.Manage);
        _store.Current = new AppConfiguration
        {
            Accounts = [_account],
            General = new GeneralSettings { NotifyOnInitialSync = true },
        };
        _time.SetLocalTimeZone(TimeZoneInfo.Utc);
        _notifications.IsSupported.Returns(true);
        _notifications.ShowAsync(Arg.Do<NotificationContent>(c => { lock (_shown) { _shown.Add(c); } }), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        _sync = new SyncCoordinator(_accounts, _store, _cache, _providers, _time, NullLogger<SyncCoordinator>.Instance);
        _operations = new MessageOperationService(_accounts, _providers, _cache, _sync, NullLogger<MessageOperationService>.Instance);
        _rules = new RuleProcessingService(_store, _cache, _ruleStore, _ruleStore, _ruleStore, _operations, _providers,
            new RuleEvaluator(), _sync, [], _time, NullLogger<RuleProcessingService>.Instance);
        _notifier = new NotificationCoordinator(_sync, _store, _cache, new DefaultNotificationTextFormatter(), [_notifications], _time,
            NullLogger<NotificationCoordinator>.Instance, _rules);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReadOnlyList<NotificationContent> Shown
    {
        get { lock (_shown) { return [.. _shown]; } }
    }

    public void Dispose()
    {
        _rules.Dispose();
        _operations.Dispose();
        _sync.Dispose();
    }

    [Fact]
    public async Task SyncCycle_RunsRulesBeforeSyncCompleted_AndSuppressedMessagesAreNotAnnounced()
    {
        _store.Current = _store.Current with
        {
            Rules =
            [
                Rule("Newsletters", SubjectContains("newsletter"), [Act(RuleActionKind.SuppressNotification), Highlight("#C0C0C0")]),
                Rule("Boss", SubjectContains("urgent"), [Highlight("#FF0000"), Act(RuleActionKind.Flag)]),
            ],
        };
        _providers.For(_account.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot("newsletter", "urgent"));
        var annotatedAtEvent = new List<bool>();
        _sync.SyncCompleted += (_, e) => annotatedAtEvent.AddRange(e.NewlyDiscovered.Select(k => _ruleStore.Peek(k) is not null));
        await _rules.StartAsync(Ct);
        await _notifier.StartAsync(Ct);

        await _sync.RefreshAsync(_account.Id, Ct);
        await TestWait.UntilAsync(() => Shown.Count > 0, "the notification");
        await TestWait.SettleAsync();

        Assert.Equal([true, true], annotatedAtEvent);
        var urgent = new MessageKey(_account.Id, "urgent");
        var newsletter = new MessageKey(_account.Id, "newsletter");
        Assert.Equal("#FF0000", _ruleStore.Peek(urgent)!.HighlightColor);
        Assert.True(_ruleStore.Peek(newsletter)!.SuppressNotification);

        var content = Assert.Single(Shown);
        Assert.Contains("urgent", content.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("newsletter", content.Body, StringComparison.Ordinal);

        // The suppressed message is recorded as handled and never announced later.
        Assert.Empty(await _cache.MarkNotifiedAsync([newsletter, urgent], Ct));

        // The active Flag action ran through the operation service once.
        var request = Assert.Single(_providers.For(_account.Id).ExecuteRequests);
        Assert.Equal(MessageOperationKind.Flag, request.Kind);
        Assert.Equal([urgent], request.Messages);

        // The message list sees the annotation through the cache.
        await _sync.RefreshAsync(_account.Id, Ct);
        Assert.Single(_providers.For(_account.Id).ExecuteRequests);

        await _notifier.StopAsync(Ct);
        await _rules.StopAsync(Ct);
    }

    [Fact]
    public async Task Notification_UsesTheRuleSound_AndEvaluatesMessagesWithoutAnnotation()
    {
        _store.Current = _store.Current with
        {
            Rules = [Rule("Ding", SubjectContains("ding"), [Act(RuleActionKind.PlaySound, "reminder")])],
        };
        var key = new MessageKey(_account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key, Subject = "ding", ReceivedUtc = Start, IsRead = false });

        // No cycle processor ran (e.g. a cancelled cycle): the coordinator evaluates the rules itself.
        await _notifier.HandleSyncCompletedAsync(new SyncCompletedEventArgs { AccountId = _account.Id, Success = true, NewlyDiscovered = [key] }, Ct);

        Assert.Equal("reminder", Assert.Single(Shown).SoundName);
        Assert.NotNull(_ruleStore.Peek(key));
    }

    [Fact]
    public async Task Notification_WhenAllMessagesAreSuppressed_ShowsNothing()
    {
        _store.Current = _store.Current with
        {
            Rules = [Rule("Quiet", SubjectContains("a"), [Act(RuleActionKind.SuppressNotification)])],
        };
        var key = new MessageKey(_account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key, Subject = "a", ReceivedUtc = Start, IsRead = false });

        await _notifier.HandleSyncCompletedAsync(new SyncCompletedEventArgs { AccountId = _account.Id, Success = true, NewlyDiscovered = [key] }, Ct);

        Assert.Empty(Shown);
        Assert.Empty(await _cache.MarkNotifiedAsync([key], Ct));
    }

    [Fact]
    public async Task Notification_IsNotSuppressed_ByARuleInSimulation()
    {
        _store.Current = _store.Current with
        {
            Rules = [Rule("Quiet", SubjectContains("a"), [Act(RuleActionKind.SuppressNotification), Act(RuleActionKind.PlaySound, "reminder")],
                mode: RuleExecutionMode.Simulation)],
        };
        var key = new MessageKey(_account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key, Subject = "a", ReceivedUtc = Start, IsRead = false });

        await _notifier.HandleSyncCompletedAsync(new SyncCompletedEventArgs { AccountId = _account.Id, Success = true, NewlyDiscovered = [key] }, Ct);

        var content = Assert.Single(Shown);
        Assert.NotEqual("reminder", content.SoundName);
    }

    [Theory]
    [InlineData(RuleActionKind.MoveToTrash)]
    [InlineData(RuleActionKind.ReportSpam)]
    [InlineData(RuleActionKind.MarkRead)]
    public async Task MessagesARuleMovedOrMarkedRead_InTheCycle_AreNotAnnounced(RuleActionKind kind)
    {
        _store.Current = _store.Current with
        {
            Rules = [Rule("Phishing", SubjectContains("phish"), [Act(kind)], authorized: true)],
        };
        _providers.For(_account.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot("phish", "hello"));
        await _rules.StartAsync(Ct);
        await _notifier.StartAsync(Ct);

        await _sync.RefreshAsync(_account.Id, Ct);
        await TestWait.UntilAsync(() => Shown.Count > 0, "the notification");
        await TestWait.SettleAsync();

        var request = Assert.Single(_providers.For(_account.Id).ExecuteRequests);
        Assert.Equal(RuleProcessingService.ToOperationKind(kind), request.Kind);
        var content = Assert.Single(Shown);
        Assert.Contains("hello", content.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("phish", content.Body, StringComparison.Ordinal);

        // Recorded as handled: never announced later either.
        Assert.Empty(await _cache.MarkNotifiedAsync([new MessageKey(_account.Id, "phish")], Ct));

        await _notifier.StopAsync(Ct);
        await _rules.StopAsync(Ct);
    }

    [Fact]
    public async Task Notification_WhenRuleLookupFails_IsShownWithoutSuppression()
    {
        var failing = Substitute.For<IRuleProcessingService>();
        failing.EnsureAnnotationsAsync(Arg.Any<AccountId>(), Arg.Any<IReadOnlyList<MessageKey>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>>>(_ => throw new InvalidOperationException("store down"));
        var notifier = new NotificationCoordinator(_sync, _store, _cache, new DefaultNotificationTextFormatter(), [_notifications], _time,
            NullLogger<NotificationCoordinator>.Instance, failing);
        var key = new MessageKey(_account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key, Subject = "a", ReceivedUtc = Start, IsRead = false });

        await notifier.HandleSyncCompletedAsync(new SyncCompletedEventArgs { AccountId = _account.Id, Success = true, NewlyDiscovered = [key] }, Ct);

        Assert.Single(Shown);
    }

    [Fact]
    public async Task CycleProcessorFailure_DoesNotPreventSyncCompleted()
    {
        var processor = Substitute.For<ISyncCycleProcessor>();
        processor.ProcessCycleAsync(Arg.Any<SyncCycleReport>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("boom")));
        using var registration = _sync.AddCycleProcessor(processor);
        var completed = 0;
        _sync.SyncCompleted += (_, _) => Interlocked.Increment(ref completed);
        _providers.For(_account.Id).SyncHandler = (_, _) => Task.FromResult(Snapshot("m1"));

        await _sync.RefreshAsync(_account.Id, Ct);

        Assert.Equal(1, completed);
        await processor.Received(1).ProcessCycleAsync(
            Arg.Is<SyncCycleReport>(r => r.Success && r.NewlyDiscovered.Count == 1),
            Arg.Any<CancellationToken>());

        registration.Dispose();
        await _sync.RefreshAsync(_account.Id, Ct);
        await processor.Received(1).ProcessCycleAsync(Arg.Any<SyncCycleReport>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CycleReport_ListsChangedMessagesSeparatelyFromNewOnes()
    {
        var reports = new List<SyncCycleReport>();
        var processor = Substitute.For<ISyncCycleProcessor>();
        processor.ProcessCycleAsync(Arg.Do<SyncCycleReport>(reports.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        using var registration = _sync.AddCycleProcessor(processor);
        var provider = _providers.For(_account.Id);
        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot("m1"));
        await _sync.RefreshAsync(_account.Id, Ct);

        provider.SyncHandler = (_, _) => Task.FromResult(Snapshot("m1", "m2"));
        await _sync.RefreshAsync(_account.Id, Ct);

        Assert.Equal(2, reports.Count);
        Assert.Equal([new MessageKey(_account.Id, "m2")], reports[1].NewlyDiscovered);
        Assert.Equal([new MessageKey(_account.Id, "m1")], reports[1].Changed);
    }

    private SyncResult Snapshot(params string[] ids) => new()
    {
        Kind = SyncResultKind.CompleteSnapshot,
        Upserts = [.. ids.Select(id => new MessageSummary
        {
            Key = new MessageKey(_account.Id, id),
            Subject = id,
            From = new MailAddress("Sender", "sender@example.com"),
            ReceivedUtc = Start,
            IsRead = false,
        })],
        CompleteIdSet = ids,
        NextCursor = "c1",
    };
}
