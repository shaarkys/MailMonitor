using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Operations;
using MailMonitor.Application.Rules;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace MailMonitor.Core.Tests.Application;

public sealed class RuleProcessingServiceTests : IDisposable
{
    internal const ProviderCapabilities ManageCapabilities =
        ProviderCapabilities.MarkReadUnread | ProviderCapabilities.FlagUnflag | ProviderCapabilities.MoveToTrash
        | ProviderCapabilities.MoveToFolder | ProviderCapabilities.ReportSpam | ProviderCapabilities.RawMime;

    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryConfigurationStore _store = new();
    private readonly FakeAccountService _accounts;
    private readonly InMemoryMailboxCache _cache = new();
    private readonly InMemoryRuleStore _ruleStore;
    private readonly FakeProviderRegistry _providers = new() { DefaultCapabilities = ManageCapabilities };
    private readonly FakeTimeProvider _time = new(Start);
    private readonly ISyncCycleProcessorRegistry _cycles = Substitute.For<ISyncCycleProcessorRegistry>();
    private readonly FakeBodyExtractor _extractor = new();
    private readonly MessageOperationService _operations;
    private readonly AccountSettings _account;
    private readonly List<RuleAnnotationsChangedEventArgs> _changes = [];
    private RuleProcessingService? _service;

    public RuleProcessingServiceTests()
    {
        _accounts = new FakeAccountService(_store);
        _ruleStore = new InMemoryRuleStore(_cache);
        _account = TestAccounts.Mock("Work", AccessMode.Manage);
        _store.Current = new AppConfiguration { Accounts = [_account] };
        _operations = new MessageOperationService(_accounts, _providers, _cache, Substitute.For<ISyncCoordinator>(),
            NullLogger<MessageOperationService>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RuleProcessingService Service => _service ??= Create();

    private FakeMailProvider Provider => _providers.For(_account.Id);

    public void Dispose()
    {
        _service?.Dispose();
        _operations.Dispose();
    }

    [Fact]
    public async Task HighlightAndCategory_ArePersisted_ForNewMessages_AndChangeIsAnnounced()
    {
        SetRules(Rule("Boss", SubjectContains("report"), [Highlight("#ff8800"), Category("Work"), Category("work")]));
        var key = AddMessage("m1", subject: "Quarterly report");
        var other = AddMessage("m2", subject: "Lunch");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key, other]), Ct);

        var annotation = Assert.IsType<RuleAnnotation>(_ruleStore.Peek(key));
        Assert.Equal("#FF8800", annotation.HighlightColor);
        Assert.Equal(["Work"], annotation.Categories);
        Assert.Equal(["Boss"], annotation.MatchedRuleNames);
        Assert.False(annotation.SuppressNotification);
        var unmatched = Assert.IsType<RuleAnnotation>(_ruleStore.Peek(other));
        Assert.False(unmatched.HasMatches);
        Assert.Null(unmatched.HighlightColor);

        var change = Assert.Single(_changes);
        Assert.Equal(_account.Id, change.AccountId);
        Assert.Contains(key, change.Keys);
        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task UnchangedAnnotations_AreNotRewritten_OnResync()
    {
        SetRules(Rule("Boss", SubjectContains("report"), [Highlight("#FF0000")]));
        var key = AddMessage("m1", subject: "report");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        Assert.Equal(1, _ruleStore.SaveCalls);
        Assert.Single(_changes);
    }

    [Fact]
    public async Task LocalActions_OfSimulationRules_AreApplied_WithoutServerCalls()
    {
        SetRules(Rule("Sim", SubjectContains("x"), [Highlight("#00FF00"), Act(RuleActionKind.SuppressNotification), Act(RuleActionKind.MarkRead)],
            mode: RuleExecutionMode.Simulation));
        var key = AddMessage("m1", subject: "x");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        var annotation = _ruleStore.Peek(key)!;
        Assert.Equal("#00FF00", annotation.HighlightColor);

        // A rule in simulation never changes what is announced.
        Assert.False(annotation.SuppressNotification);
        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task RuleChange_RecomputesAnnotations_OfAllCachedMessages_InTheBackground()
    {
        var ruleId = Guid.NewGuid();
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")], id: ruleId));
        var keys = Enumerable.Range(0, RuleProcessingService.BatchSize + 30).Select(i => AddMessage("m" + i, subject: "a" + i)).ToList();
        await Service.RecomputeAnnotationsAsync(Ct);
        Assert.All(keys, k => Assert.Equal("#FF0000", _ruleStore.Peek(k)!.HighlightColor));

        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#0000FF")], id: ruleId));
        Service.RequestRecompute();
        await Service.WhenRecomputeIdleAsync().WaitAsync(TestWait.Timeout, Ct);

        Assert.All(keys, k => Assert.Equal("#0000FF", _ruleStore.Peek(k)!.HighlightColor));
        Assert.Contains(_changes, c => c.IsBulkChange);
        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task RuleChange_DetectedDuringCycle_SchedulesRecompute()
    {
        var ruleId = Guid.NewGuid();
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")], id: ruleId));
        var old = AddMessage("old", subject: "a");
        var fresh = AddMessage("new", subject: "a");
        await Service.ProcessCycleAsync(Cycle(newKeys: [old]), Ct);

        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#00FF00")], id: ruleId));
        await Service.ProcessCycleAsync(Cycle(newKeys: [fresh]), Ct);
        await Service.WhenRecomputeIdleAsync().WaitAsync(TestWait.Timeout, Ct);

        Assert.Equal("#00FF00", _ruleStore.Peek(fresh)!.HighlightColor);
        Assert.Equal("#00FF00", _ruleStore.Peek(old)!.HighlightColor);
    }

    [Fact]
    public async Task Recompute_WithoutEnabledRules_ClearsAnnotations()
    {
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")]));
        var key = AddMessage("m1", subject: "a");
        await Service.RecomputeAnnotationsAsync(Ct);
        Assert.NotNull(_ruleStore.Peek(key));

        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")]) with { IsEnabled = false });
        await Service.RecomputeAnnotationsAsync(Ct);

        Assert.Null(_ruleStore.Peek(key));
        var annotations = await Service.EnsureAnnotationsAsync(_account.Id, [key], Ct);
        Assert.Empty(annotations);
    }

    [Fact]
    public async Task Simulation_NeverCallsOperations_AndRecordsWhatItWouldDoOnce()
    {
        var rule = Rule("Spam", SubjectContains("win"), [Act(RuleActionKind.MarkRead), Trash()], mode: RuleExecutionMode.Simulation);
        SetRules(rule);
        var key = AddMessage("m1", subject: "You win");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        var summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, ExecuteServerActions = true }, Ct);

        Assert.Empty(Provider.ExecuteRequests);
        Assert.Equal(0, summary.ActionsExecuted);
        var history = _ruleStore.History;
        Assert.Equal(2, history.Count);
        Assert.All(history, e => Assert.Equal(RuleHistoryOutcome.Simulated, e.Outcome));
        Assert.Contains(history, e => e.Action == RuleActionKind.MarkRead && e.Reason is null);
        Assert.Contains(history, e => e.Action == RuleActionKind.MoveToTrash && e.Reason == RuleHistoryReasons.NotAuthorized);
        Assert.All(history, e => Assert.Equal("You win", e.Subject));
    }

    [Fact]
    public async Task ActiveNonDestructiveAction_ExecutesOnce_AndIsNeverRepeated()
    {
        SetRules(Rule("Flag it", SubjectContains("invoice"), [Act(RuleActionKind.Flag)]));
        var key = AddMessage("m1", subject: "invoice 42");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        // The server state did not change in the cache (no sync yet); a re-sync and a re-evaluation must not repeat it.
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, ExecuteServerActions = true }, Ct);
        var restarted = Create();
        await restarted.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        var request = Assert.Single(Provider.ExecuteRequests);
        Assert.Equal(MessageOperationKind.Flag, request.Kind);
        Assert.Equal([key], request.Messages);
        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleHistoryOutcome.Executed, entry.Outcome);
        Assert.Equal(RuleActionKind.Flag, entry.Action);
    }

    [Fact]
    public async Task EditedRule_IsANewDefinition_AndMayActAgain_ButRenamedRuleIsNot()
    {
        var id = Guid.NewGuid();
        SetRules(Rule("Flag", SubjectContains("a"), [Act(RuleActionKind.MarkRead)], id: id));
        var key = AddMessage("m1", subject: "a");
        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        SetRules(Rule("Renamed", SubjectContains("a"), [Act(RuleActionKind.MarkRead)], id: id) with { Order = 5 });
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        Assert.Single(Provider.ExecuteRequests);

        SetRules(Rule("Renamed", SubjectContains("a"), [Act(RuleActionKind.MarkRead), Act(RuleActionKind.Flag)], id: id));
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        Assert.Equal([MessageOperationKind.MarkRead, MessageOperationKind.MarkRead, MessageOperationKind.Flag],
            Provider.ExecuteRequests.Select(r => r.Kind));
    }

    [Fact]
    public async Task MarkRead_WithoutServerReadState_MarksTheMessageReadLocally()
    {
        _providers.DefaultCapabilities = ManageCapabilities & ~ProviderCapabilities.MarkReadUnread;
        SetRules(Rule("Read", SubjectContains("a"), [Act(RuleActionKind.MarkRead)]));
        var key = AddMessage("m1", subject: "a", isRead: null);
        await _cache.MarkNewAsync([key], Ct);

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        var cached = (await _cache.GetAsync(key, Ct))!;
        Assert.True(cached.Local.LocalRead);
        Assert.False(cached.Local.IsNew);
        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleHistoryOutcome.Executed, entry.Outcome);
        Assert.Equal(RuleHistoryReasons.LocalOnly, entry.Reason);
    }

    [Fact]
    public async Task MarkRead_OnReadOnlyPop3Account_MarksLocallyOnce_WithoutContactingTheServer()
    {
        _store.Current = _store.Current with { Accounts = [_account with { Protocol = MailProtocol.Pop3, AccessMode = AccessMode.ReadOnly }] };
        SetRules(Rule("Read", SubjectContains("a"), [Act(RuleActionKind.MarkRead), Act(RuleActionKind.Flag)]));
        var key = AddMessage("m1", subject: "a", isRead: null);
        await _cache.MarkNewAsync([key], Ct);

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        var cached = (await _cache.GetAsync(key, Ct))!;
        Assert.True(cached.Local.LocalRead);
        Assert.False(cached.Local.IsNew);
        var read = Assert.Single(_ruleStore.History, e => e.Action == RuleActionKind.MarkRead);
        Assert.Equal(RuleHistoryOutcome.Executed, read.Outcome);
        Assert.Equal(RuleHistoryReasons.LocalOnly, read.Reason);
        Assert.Equal(RuleHistoryReasons.ReadOnlyAccount, Assert.Single(_ruleStore.History, e => e.Action == RuleActionKind.Flag).Reason);

        // The user marks it unread again: the rule does not repeat the action.
        await _cache.SetLocalReadAsync([key], false, Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        Assert.False((await _cache.GetAsync(key, Ct))!.Local.LocalRead);
    }

    [Fact]
    public async Task SuppressedNotification_ClearsTheNewFlag_ButOnlyForMatchingMessages()
    {
        SetRules(Rule("Quiet", SubjectContains("news"), [Act(RuleActionKind.SuppressNotification)]));
        var quiet = AddMessage("m1", subject: "newsletter");
        var other = AddMessage("m2", subject: "hello");
        await _cache.MarkNewAsync([quiet, other], Ct);

        await Service.ProcessCycleAsync(Cycle(newKeys: [quiet, other]), Ct);

        Assert.False((await _cache.GetAsync(quiet, Ct))!.Local.IsNew);
        Assert.True((await _cache.GetAsync(other, Ct))!.Local.IsNew);
        Assert.False((await _cache.GetAsync(quiet, Ct))!.IsEffectivelyRead);
    }

    [Fact]
    public async Task AlreadyAppliedState_IsNotSentToTheServer()
    {
        SetRules(Rule("Read", SubjectContains("a"), [Act(RuleActionKind.MarkRead)]));
        var key = AddMessage("m1", subject: "a", isRead: true);

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        Assert.Equal(RuleHistoryReasons.AlreadyApplied, Assert.Single(_ruleStore.History).Reason);
    }

    [Fact]
    public async Task DestructiveAction_WithoutAuthorization_IsSkipped()
    {
        SetRules(Rule("Trash", SubjectContains("a"), [Trash()], authorized: false));
        var key = AddMessage("m1", subject: "a");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleHistoryOutcome.Skipped, entry.Outcome);
        Assert.Equal(RuleHistoryReasons.NotAuthorized, entry.Reason);
    }

    [Fact]
    public async Task ServerActions_OnReadOnlyAccount_AreSkipped_EvenWhenAuthorized()
    {
        _store.Current = _store.Current with { Accounts = [_account with { AccessMode = AccessMode.ReadOnly }] };
        SetRules(Rule("Trash", SubjectContains("a"), [Trash(), Act(RuleActionKind.Flag)], authorized: true));
        var key = AddMessage("m1", subject: "a");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        Assert.Equal(2, _ruleStore.History.Count);
        Assert.All(_ruleStore.History, e => Assert.Equal(RuleHistoryReasons.ReadOnlyAccount, e.Reason));
    }

    [Fact]
    public async Task AuthorizedActiveDestructiveAction_OnManageAccount_MovesToTrash_ThroughTheOperationService()
    {
        SetRules(Rule("Trash", SubjectContains("spam"), [Act(RuleActionKind.MarkRead), Trash()], authorized: true));
        var key = AddMessage("m1", subject: "spam");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        // Non-destructive first: after a move the key is no longer valid.
        Assert.Equal([MessageOperationKind.MarkRead, MessageOperationKind.MoveToTrash], Provider.ExecuteRequests.Select(r => r.Kind));
        Assert.All(_ruleStore.History, e => Assert.Equal(RuleHistoryOutcome.Executed, e.Outcome));
        Assert.Contains(_cache.OperationRecords, r => r.Kind == MessageOperationKind.MoveToTrash && r.State == OperationState.Confirmed);
    }

    [Fact]
    public async Task MoveToFolder_UsesTheTargetFolder_AndMissingCapabilityIsRecordedAsFailure()
    {
        _providers.DefaultCapabilities = ManageCapabilities & ~ProviderCapabilities.ReportSpam;
        SetRules(
            Rule("Move", SubjectContains("news"), [Move("Archive/News")], authorized: true),
            Rule("Spam", SubjectContains("junk"), [Act(RuleActionKind.ReportSpam)], authorized: true));
        var news = AddMessage("m1", subject: "news");
        var junk = AddMessage("m2", subject: "junk");

        await Service.ProcessCycleAsync(Cycle(newKeys: [news, junk]), Ct);

        var request = Assert.Single(Provider.ExecuteRequests);
        Assert.Equal(MessageOperationKind.MoveToFolder, request.Kind);
        Assert.Equal("Archive/News", request.TargetFolderId);
        var failed = Assert.Single(_ruleStore.History, e => e.Outcome == RuleHistoryOutcome.Failed);
        Assert.Equal(MessageOperationService.RejectionCodes.CapabilityMissing, failed.Reason);
    }

    [Fact]
    public async Task DestructiveMaximumPerRun_IsEnforced_AndTheRestCanRunLater()
    {
        _store.Current = _store.Current with { General = _store.Current.General with { MaxDestructiveRuleActionsPerRun = 2 } };
        SetRules(Rule("Trash", SubjectContains("spam"), [Trash()], authorized: true));
        var keys = Enumerable.Range(0, 5).Select(i => AddMessage("m" + i, subject: "spam " + i)).ToList();

        var first = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = keys, ExecuteServerActions = true }, Ct);

        Assert.Equal(2, Provider.ExecuteRequests.Count);
        Assert.True(first.DestructiveLimitReached);
        Assert.Equal(2, first.ActionsExecuted);
        Assert.Equal(3, first.ActionsSkipped);
        Assert.Contains(first.Warnings, w => w.Kind == RuleWarningKind.DestructiveLimitReached);
        Assert.Equal(3, _ruleStore.History.Count(e => e.Reason == RuleHistoryReasons.DestructiveLimitReached));

        var second = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = keys, ExecuteServerActions = true }, Ct);
        Assert.Equal(4, Provider.ExecuteRequests.Count);
        Assert.Equal(4, Provider.ExecuteRequests.SelectMany(r => r.Messages).Distinct().Count());
        Assert.True(second.DestructiveLimitReached);
    }

    [Fact]
    public async Task ZeroMaximum_DisablesDestructiveActions_ButNotOthers()
    {
        _store.Current = _store.Current with { General = _store.Current.General with { MaxDestructiveRuleActionsPerRun = 0 } };
        SetRules(Rule("Trash", SubjectContains("spam"), [Act(RuleActionKind.Flag), Trash()], authorized: true));
        var key = AddMessage("m1", subject: "spam");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Equal([MessageOperationKind.Flag], Provider.ExecuteRequests.Select(r => r.Kind));
    }

    [Fact]
    public async Task Protect_FromAnEarlierRule_BlocksDestructiveActions()
    {
        SetRules(
            Rule("White list", SenderIs("friend@example.com"), [Protect()], order: 1),
            Rule("Trash all", SubjectContains("offer"), [Trash(), Highlight("#123456")], order: 2, authorized: true));
        var key = AddMessage("m1", subject: "offer", from: "friend@example.com");
        var other = AddMessage("m2", subject: "offer", from: "shop@example.net");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key, other]), Ct);

        var request = Assert.Single(Provider.ExecuteRequests);
        Assert.Equal([other], request.Messages);
        Assert.Equal("#123456", _ruleStore.Peek(key)!.HighlightColor);
        Assert.Contains(_ruleStore.History, e => e.Message == key && e.Reason == RuleHistoryReasons.Protected);
    }

    [Fact]
    public async Task StopProcessing_Order_AndAccountScope_AreRespected()
    {
        var otherAccount = AccountId.New();
        SetRules(
            Rule("Later", SubjectContains("a"), [Highlight("#0000FF"), Category("later")], order: 2),
            Rule("First", SubjectContains("a"), [Highlight("#FF0000")], order: 1, stop: true),
            Rule("Elsewhere", SubjectContains("b"), [Highlight("#00FF00")], order: 0) with { AccountScope = [otherAccount] },
            Rule("Here", SubjectContains("b"), [Category("here")], order: 3) with { AccountScope = [_account.Id] });
        var a = AddMessage("m1", subject: "a");
        var b = AddMessage("m2", subject: "b");

        await Service.ProcessCycleAsync(Cycle(newKeys: [a, b]), Ct);

        var first = _ruleStore.Peek(a)!;
        Assert.Equal("#FF0000", first.HighlightColor);
        Assert.Equal(["First"], first.MatchedRuleNames);
        Assert.Empty(first.Categories);
        var second = _ruleStore.Peek(b)!;
        Assert.Null(second.HighlightColor);
        Assert.Equal(["here"], second.Categories);
    }

    [Fact]
    public async Task AccountRuleAssignment_RestrictsTheRules()
    {
        var assigned = Rule("Assigned", SubjectContains("a"), [Category("assigned")]);
        var other = Rule("Other", SubjectContains("a"), [Category("other")]);
        _store.Current = _store.Current with { Accounts = [_account with { RuleIds = [assigned.Id] }] };
        SetRules(assigned, other);
        var key = AddMessage("m1", subject: "a");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Equal(["assigned"], _ruleStore.Peek(key)!.Categories);
    }

    [Fact]
    public async Task Body_IsNotFetched_WhenNoRuleNeedsIt()
    {
        SetRules(Rule("Subject", SubjectContains("a"), [Highlight("#FF0000")]));
        var key = AddMessage("m1", subject: "a");
        Provider.RawHandler = WriteRaw("hello");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.Equal(0, Provider.RawDownloads);
        Assert.Equal(0, _extractor.Calls);
    }

    [Fact]
    public async Task Body_IsFetchedOnce_Bounded_AndReusedFromMemory()
    {
        SetRules(Rule("Body", BodyContains("unsubscribe"), [Highlight("#AAAAAA")]));
        var key = AddMessage("m1", subject: "news", size: 1000);
        long? requestedMax = null;
        Provider.RawHandler = (k, destination, max, ct) =>
        {
            requestedMax = max;
            return WriteRaw("Click to UNSUBSCRIBE now")(k, destination, max, ct);
        };

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        SetRules(Rule("Body", BodyContains("unsubscribe"), [Highlight("#BBBBBB")]));
        await Service.RecomputeAnnotationsAsync(Ct);

        Assert.Equal(1, Provider.RawDownloads);
        Assert.Equal(new RuleExecutionSettings().MaxBodyFetchBytes, requestedMax);
        Assert.Equal("#BBBBBB", _ruleStore.Peek(key)!.HighlightColor);
    }

    [Fact]
    public async Task Body_TooLarge_Disabled_OrOverBudget_IsNotFetched_AndProducesAWarning()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = WriteRaw("x");
        var large = AddMessage("large", subject: "s", size: 10_000_000);

        var summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [large] }, Ct);
        Assert.Equal(0, Provider.RawDownloads);
        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.BodyUnavailable);
        Assert.False(_ruleStore.Peek(large)!.HasMatches);

        _store.Current = _store.Current with { RuleExecution = new RuleExecutionSettings { AllowBodyFetchForRules = false } };
        var small = AddMessage("small", subject: "s", size: 100);
        summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [small] }, Ct);
        Assert.Equal(0, Provider.RawDownloads);
        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.BodyUnavailable);

        _store.Current = _store.Current with { RuleExecution = new RuleExecutionSettings { MaxBodyFetchesPerCycle = 2 } };
        var many = Enumerable.Range(0, 5).Select(i => AddMessage("b" + i, subject: "s", size: 100)).ToList();
        summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = many }, Ct);
        Assert.Equal(2, Provider.RawDownloads);
        Assert.Equal(2, summary.BodiesFetched);
        Assert.Equal(2, many.Count(k => _ruleStore.Peek(k)!.HasMatches));
    }

    [Fact]
    public async Task Body_ProviderFailure_IsAWarning_NotAnException()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = (_, _, _, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Connection lost.");
        var key = AddMessage("m1", subject: "s");

        var summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [key] }, Ct);

        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.BodyUnavailable);
        Assert.False(_ruleStore.Peek(key)!.HasMatches);
    }

    [Fact]
    public async Task Body_WithoutExtractor_IsUnavailable()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = WriteRaw("x");
        var key = AddMessage("m1", subject: "s");
        using var service = Create(withExtractor: false);

        var summary = await service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [key] }, Ct);

        Assert.Equal(0, Provider.RawDownloads);
        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.BodyUnavailable);
    }

    [Fact]
    public async Task RegexTimeout_ProducesAWarning_NotACrash()
    {
        SetRules(Rule("Evil", Condition(RuleField.Subject, RuleOperator.Regex, "^(a+)+$"), [Highlight("#FF0000")]));
        var key = AddMessage("m1", subject: new string('a', 5000) + "!");
        using var service = Create(evaluator: new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.FromMilliseconds(1) }));

        var summary = await service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [key] }, Ct);

        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.RegexTimeout);
        Assert.False(_ruleStore.Peek(key)!.HasMatches);
    }

    [Fact]
    public async Task FailedCycle_AnnotatesLocally_AndDefersServerActionsToTheNextSuccessfulCycle()
    {
        SetRules(Rule("Flag", SubjectContains("a"), [Act(RuleActionKind.Flag), Highlight("#FF0000")]));
        var key = AddMessage("m1", subject: "a");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key], success: false), Ct);
        Assert.Equal("#FF0000", _ruleStore.Peek(key)!.HighlightColor);
        Assert.Empty(Provider.ExecuteRequests);

        await Service.ProcessCycleAsync(Cycle(), Ct);
        Assert.Single(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task EnsureAnnotations_EvaluatesMissingOnes_WithoutServerActions()
    {
        SetRules(Rule("Quiet", SubjectContains("a"), [Act(RuleActionKind.SuppressNotification), Act(RuleActionKind.Flag)]));
        var key = AddMessage("m1", subject: "a");
        var foreign = new MessageKey(AccountId.New(), "x");

        var annotations = await Service.EnsureAnnotationsAsync(_account.Id, [key, foreign], Ct);

        Assert.True(annotations[key].SuppressNotification);
        Assert.False(annotations.ContainsKey(foreign));
        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task Simulate_EvaluatesUnsavedRules_AndWritesNothing()
    {
        var a = AddMessage("m1", subject: "Invoice 1");
        AddMessage("m2", subject: "Hello");
        var draft = Rule("Draft", SubjectContains("invoice"), [Trash()], authorized: true);

        var result = await Service.SimulateAsync([draft], new RuleSimulationRequest { AccountId = _account.Id }, Ct);

        Assert.Equal(2, result.MessagesEvaluated);
        var item = Assert.Single(result.Matches);
        Assert.Equal(a, item.Key);
        Assert.Equal("Invoice 1", item.Subject);
        Assert.Null(_ruleStore.Peek(a));
        Assert.Empty(_ruleStore.History);
        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task UnknownAccount_IsIgnored()
    {
        SetRules(Rule("Flag", SubjectContains("a"), [Act(RuleActionKind.Flag)]));
        var foreignAccount = AccountId.New();
        var key = new MessageKey(foreignAccount, "m1");
        _cache.AddMessage(new MessageSummary { Key = key, Subject = "a", ReceivedUtc = Start });

        await Service.ProcessCycleAsync(new SyncCycleReport { AccountId = foreignAccount, Success = true, NewlyDiscovered = [key] }, Ct);

        Assert.Null(_ruleStore.Peek(key));
        Assert.Empty(_ruleStore.History);
    }

    [Fact]
    public async Task StartAsync_RegistersAsCycleProcessor_AndStopAsyncRemovesIt()
    {
        var registration = Substitute.For<IDisposable>();
        _cycles.AddCycleProcessor(Arg.Any<ISyncCycleProcessor>()).Returns(registration);

        await Service.StartAsync(Ct);
        await Service.StopAsync(Ct);

        _cycles.Received(1).AddCycleProcessor(Service);
        registration.Received(1).Dispose();
    }

    [Fact]
    public void Colors_AreNormalized_AndInvalidOnesRejected()
    {
        Assert.True(RuleProcessingService.TryNormalizeColor("#a1b2c3", out var color));
        Assert.Equal("#A1B2C3", color);
        Assert.True(RuleProcessingService.TryNormalizeColor("00ff00", out color));
        Assert.Equal("#00FF00", color);
        Assert.False(RuleProcessingService.TryNormalizeColor("red", out _));
        Assert.False(RuleProcessingService.TryNormalizeColor("#12345", out _));
        Assert.False(RuleProcessingService.TryNormalizeColor(null, out _));
    }

    [Fact]
    public void Annotation_TakesFirstColour_AndBoundsCategoriesAndSoundNames()
    {
        var key = new MessageKey(_account.Id, "m");
        var first = Rule("A", SubjectContains("a"), [Highlight("bad"), Highlight("#111111"), Act(RuleActionKind.PlaySound, "..\\evil.wav")]);
        var second = Rule("B", SubjectContains("a"), [Highlight("#222222"), Act(RuleActionKind.PlaySound, "chime"),
            .. Enumerable.Range(0, 40).Select(i => Category("c" + i))]);
        var result = new RuleEvaluationResult(
            [new RuleMatch(first, first.Actions, false), new RuleMatch(second, second.Actions, false)], [], false, []);

        var annotation = RuleProcessingService.BuildAnnotation(key, result, "h", Start);

        Assert.Equal("#111111", annotation.HighlightColor);
        Assert.Equal(RuleAnnotation.MaxCategories, annotation.Categories.Count);
        Assert.True(annotation.SoundRequested);
        Assert.Equal("chime", annotation.SoundName);
        Assert.Equal(["A", "B"], annotation.MatchedRuleNames);
    }

    [Fact]
    public async Task Recompute_NeverDownloadsBodies()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = WriteRaw("x");
        var key = AddMessage("m1", subject: "s");

        var summary = await Service.RecomputeAnnotationsAsync(Ct);

        Assert.Equal(0, Provider.RawDownloads);
        Assert.Equal(1, summary.MessagesEvaluated);
        Assert.False(_ruleStore.Peek(key)!.HasMatches);
    }

    [Fact]
    public async Task FailedCycle_DoesNotDownloadBodies()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = WriteRaw("x");
        var keys = Enumerable.Range(0, 3).Select(i => AddMessage("m" + i, subject: "s")).ToList();

        await Service.ProcessCycleAsync(Cycle(newKeys: keys, success: false), Ct);

        Assert.Equal(0, Provider.RawDownloads);
        Assert.All(keys, k => Assert.NotNull(_ruleStore.Peek(k)));
    }

    [Fact]
    public async Task DisabledAccount_IsEvaluatedLocally_WithoutDownloadsOrServerActions()
    {
        _store.Current = _store.Current with { Accounts = [_account with { IsEnabled = false }] };
        SetRules(
            Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]),
            Rule("Flag", SubjectContains("s"), [Act(RuleActionKind.Flag), Category("seen")], order: 1));
        Provider.RawHandler = WriteRaw("x");
        var key = AddMessage("m1", subject: "s");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [key], ExecuteServerActions = true }, Ct);
        await Service.EnsureAnnotationsAsync(_account.Id, [key], Ct);

        Assert.Equal(0, Provider.RawDownloads);
        Assert.Empty(Provider.ExecuteRequests);
        Assert.Equal(["seen"], _ruleStore.Peek(key)!.Categories);
    }

    [Fact]
    public async Task BodyDownloadFailure_StopsFurtherDownloadsOfTheRun()
    {
        SetRules(Rule("Body", BodyContains("x"), [Highlight("#AAAAAA")]));
        Provider.RawHandler = (_, _, _, _) => throw new MailProviderException(ProviderErrorCategory.Network, "Connection lost.");
        var keys = Enumerable.Range(0, 5).Select(i => AddMessage("m" + i, subject: "s")).ToList();

        var summary = await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = keys }, Ct);

        Assert.Equal(1, Provider.RawDownloads);
        Assert.Equal(5, summary.MessagesEvaluated);
        Assert.Contains(summary.Warnings, w => w.Kind == RuleWarningKind.BodyUnavailable);
    }

    [Fact]
    public async Task AlreadyAppliedSkip_ConsumesTheAction_SoAManualUnreadIsNotOverridden()
    {
        SetRules(Rule("Read", SubjectContains("a"), [Act(RuleActionKind.MarkRead)]));
        var key = AddMessage("m1", subject: "a", isRead: true);
        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        // The user marks the message unread in another client; the server reports it as changed.
        _cache.AddMessage((await _cache.GetAsync(key, Ct))!.Summary with { IsRead = false });
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task MessageRestoredFromTrash_UnderANewKey_IsNotTrashedAgain()
    {
        SetRules(Rule("Trash", SubjectContains("offer"), [Trash()], authorized: true));
        var original = AddMessage("INBOX\n1\n10", subject: "offer", messageId: "<abc@example.com>");
        await Service.ProcessCycleAsync(Cycle(newKeys: [original]), Ct);
        Assert.Single(Provider.ExecuteRequests);

        // Moved back by the user: the server assigns a new UID; a UIDVALIDITY reset looks the same.
        var restored = AddMessage("INBOX\n1\n11", subject: "offer", messageId: "<abc@example.com>");
        await Service.ProcessCycleAsync(Cycle(newKeys: [restored]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [restored]), Ct);

        Assert.Single(Provider.ExecuteRequests);
        var skipped = Assert.Single(_ruleStore.History, e => e.Message == restored);
        Assert.Equal(RuleHistoryOutcome.Skipped, skipped.Outcome);
        Assert.Equal(RuleHistoryReasons.AlreadyProcessed, skipped.Reason);

        // A different message (other Message-ID) is still processed.
        var other = AddMessage("INBOX\n1\n12", subject: "offer", messageId: "<def@example.com>");
        await Service.ProcessCycleAsync(Cycle(newKeys: [other]), Ct);
        Assert.Equal(2, Provider.ExecuteRequests.Count);
    }

    [Fact]
    public void ContentIdentity_DependsOnMessageIdSenderAndSubject_AndNeedsAMessageId()
    {
        var a = new MessageSummary { Key = new MessageKey(_account.Id, "1"), Subject = "s", From = new MailAddress(null, "A@x.org"), InternetMessageId = "<id@x>" };
        Assert.Null(RuleProcessingService.ContentIdentity(a with { InternetMessageId = null }));
        var identity = RuleProcessingService.ContentIdentity(a)!.Value;
        Assert.StartsWith(RuleProcessingService.ContentIdentityPrefix, identity.ProviderMessageId, StringComparison.Ordinal);
        Assert.Equal(identity, RuleProcessingService.ContentIdentity(a with { Key = new MessageKey(_account.Id, "2"), From = new MailAddress("A", "a@x.org") }));
        Assert.NotEqual(identity, RuleProcessingService.ContentIdentity(a with { Subject = "t" }));
        Assert.NotEqual(identity, RuleProcessingService.ContentIdentity(a with { From = new MailAddress(null, "b@x.org") }));
    }

    [Fact]
    public async Task RepeatedRegexTimeouts_SuspendTheRuleForTheRestOfTheRun()
    {
        var evil = Rule("Evil", Condition(RuleField.Subject, RuleOperator.Regex, "^(a+)+$"), [Highlight("#FF0000")]);
        SetRules(evil, Rule("Plain", SubjectContains("a"), [Category("plain")], order: 1));
        var keys = Enumerable.Range(0, 8).Select(i => AddMessage("m" + i, subject: new string('a', 5000) + "!")).ToList();
        var counting = new CountingEvaluator(new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.FromMilliseconds(1) }), evil.Id);
        using var service = Create(evaluator: counting);

        var summary = await service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = keys }, Ct);

        Assert.Equal(RuleProcessingService.MaxRegexTimeoutsPerRule, counting.CallsWithRule);
        Assert.Contains(summary.Warnings, w => w.RuleId == evil.Id && w.Message.Contains("rest of this run", StringComparison.Ordinal));
        Assert.All(keys, k => Assert.Equal(["plain"], _ruleStore.Peek(k)!.Categories));

        // A new run starts with a fresh breaker.
        await service.RunAsync(new RuleRunRequest { AccountId = _account.Id, Messages = [keys[0]] }, Ct);
        Assert.Equal(RuleProcessingService.MaxRegexTimeoutsPerRule + 1, counting.CallsWithRule);
    }

    [Fact]
    public async Task SuspendedProtectRule_HoldsBackDestructiveActions_UntilTheNextCycle()
    {
        var protect = Rule("Keep", Condition(RuleField.Subject, RuleOperator.Regex, "^(a+)+$"), [Protect()], order: 0);
        SetRules(protect, Rule("Trash", SubjectContains("a"), [Trash()], order: 1, authorized: true));
        var keys = Enumerable.Range(0, 6).Select(i => AddMessage("m" + i, subject: new string('a', 5000) + "!")).ToList();
        using var service = Create(evaluator: new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.FromMilliseconds(1) }));

        await service.ProcessCycleAsync(Cycle(newKeys: keys), Ct);

        // A timed-out condition is unknown (does not protect) until the breaker trips; from the message that tripped it
        // on, destructive actions are held back (no ledger entry) and deferred to the next successful cycle.
        Assert.Equal(RuleProcessingService.MaxRegexTimeoutsPerRule - 1, Provider.ExecuteRequests.Count);

        SetRules(protect with { Conditions = new RuleConditionGroup { Conditions = [SubjectContains("zzz")] } },
            Rule("Trash", SubjectContains("a"), [Trash()], order: 1, authorized: true));
        await service.ProcessCycleAsync(Cycle(), Ct);
        Assert.Equal(keys.Count, Provider.ExecuteRequests.Count);
        Assert.Equal(keys.Count, Provider.ExecuteRequests.SelectMany(r => r.Messages).Distinct().Count());
    }

    [Fact]
    public async Task Recompute_IsNotStoppedByManyMessagesOfAnAccountThatIsNoLongerConfigured()
    {
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")]));
        var orphanAccount = AccountId.New();
        for (var i = 0; i < RuleProcessingService.BatchSize + 20; i++)
        {
            var orphan = new MessageKey(orphanAccount, "o" + i);
            _cache.AddMessage(new MessageSummary { Key = orphan, Subject = "a", ReceivedUtc = Start.AddDays(1) });
        }

        var older = Enumerable.Range(0, 5).Select(i => AddMessage("m" + i, subject: "a")).ToList();

        await Service.RecomputeAnnotationsAsync(Ct);

        Assert.All(older, k => Assert.Equal("#FF0000", _ruleStore.Peek(k)!.HighlightColor));
    }

    [Fact]
    public async Task AccountRename_MakesAnnotationsOutdated_AndAccountsChangedSchedulesARecompute()
    {
        SetRules(Rule("Work", Condition(RuleField.Account, RuleOperator.Contains, "Office"), [Category("office")]));
        var key = AddMessage("m1", subject: "a");
        await Service.StartAsync(Ct);
        await Service.WhenRecomputeIdleAsync().WaitAsync(TestWait.Timeout, Ct);
        Assert.Empty(_ruleStore.Peek(key)!.Categories);

        _store.Current = _store.Current with { Accounts = [_account with { DisplayName = "Office" }] };
        _accounts.RaiseAccountsChanged();
        await Service.WhenRecomputeIdleAsync().WaitAsync(TestWait.Timeout, Ct);

        Assert.Equal(["office"], _ruleStore.Peek(key)!.Categories);
        await Service.StopAsync(Ct);
    }

    [Fact]
    public async Task RulesChangedOutsideTheRulesWindow_AreDetectedByTheNextCycle_EvenWithoutNewMail()
    {
        var id = Guid.NewGuid();
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#FF0000")], id: id));
        var key = AddMessage("m1", subject: "a");
        await Service.RecomputeAnnotationsAsync(Ct);

        // For example a PopMan import that wrote rules directly to the configuration.
        SetRules(Rule("Color", SubjectContains("a"), [Highlight("#00FF00")], id: id));
        await Service.ProcessCycleAsync(Cycle(), Ct);
        await Service.WhenRecomputeIdleAsync().WaitAsync(TestWait.Timeout, Ct);

        Assert.Equal("#00FF00", _ruleStore.Peek(key)!.HighlightColor);
    }

    [Fact]
    public async Task CancelledCycle_DefersServerActions_ToTheNextSuccessfulCycle()
    {
        SetRules(Rule("Flag", SubjectContains("a"), [Act(RuleActionKind.Flag)]));
        var key = AddMessage("m1", subject: "a");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Service.ProcessCycleAsync(Cycle(newKeys: [key], success: false), cancelled.Token);
        Assert.Empty(Provider.ExecuteRequests);

        await Service.ProcessCycleAsync(Cycle(), Ct);
        Assert.Single(Provider.ExecuteRequests);
    }

    [Fact]
    public async Task DeferredServerActions_AreRestored_WhenProcessingFails_AndRunOnceOnTheNextCycle()
    {
        SetRules(Rule("Flag", SubjectContains("a"), [Act(RuleActionKind.Flag)]));
        var key = AddMessage("m1", subject: "a");
        var evaluator = new ThrowOnceEvaluator(new RuleEvaluator());
        using var service = Create(evaluator: evaluator);

        await service.ProcessCycleAsync(Cycle(newKeys: [key], success: false), Ct);
        Assert.Empty(Provider.ExecuteRequests);

        evaluator.ThrowNext = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessCycleAsync(Cycle(), Ct));
        Assert.Empty(Provider.ExecuteRequests);

        await service.ProcessCycleAsync(Cycle(), Ct);
        Assert.Single(Provider.ExecuteRequests);

        await service.ProcessCycleAsync(Cycle(), Ct);
        Assert.Single(Provider.ExecuteRequests);
    }

    private sealed class ThrowOnceEvaluator(IRuleEvaluator inner) : IRuleEvaluator
    {
        public bool ThrowNext { get; set; }

        public RuleEvaluationResult Evaluate(IReadOnlyList<MailRule> rules, RuleEvaluationContext context)
        {
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new InvalidOperationException("Simulated evaluator failure.");
            }

            return inner.Evaluate(rules, context);
        }
    }

    [Fact]
    public void SimulationMatches_DoNotSuppressOrSelectTheSound()
    {
        var key = new MessageKey(_account.Id, "m");
        var rule = Rule("Sim", SubjectContains("a"), [Act(RuleActionKind.SuppressNotification), Act(RuleActionKind.PlaySound, "chime"), Highlight("#123456")],
            mode: RuleExecutionMode.Simulation);
        var result = new RuleEvaluationResult([new RuleMatch(rule, rule.Actions, true)], [], false, []);

        var annotation = RuleProcessingService.BuildAnnotation(key, result, "h", Start);

        Assert.False(annotation.SuppressNotification);
        Assert.False(annotation.SoundRequested);
        Assert.Equal("#123456", annotation.HighlightColor);
    }

    private sealed class CountingEvaluator(IRuleEvaluator inner, Guid ruleId) : IRuleEvaluator
    {
        public int CallsWithRule { get; private set; }

        public RuleEvaluationResult Evaluate(IReadOnlyList<MailRule> rules, RuleEvaluationContext context)
        {
            if (rules.Any(r => r.Id == ruleId))
            {
                CallsWithRule++;
            }

            return inner.Evaluate(rules, context);
        }
    }

    private RuleProcessingService Create(bool withExtractor = true, IRuleEvaluator? evaluator = null)
    {
        var service = new RuleProcessingService(
            _store,
            _cache,
            _ruleStore,
            _ruleStore,
            _ruleStore,
            _operations,
            _providers,
            evaluator ?? new RuleEvaluator(),
            _cycles,
            withExtractor ? [_extractor] : [],
            _time,
            NullLogger<RuleProcessingService>.Instance,
            _accounts);
        service.AnnotationsChanged += (_, e) =>
        {
            lock (_changes)
            {
                _changes.Add(e);
            }
        };
        return service;
    }

    private void SetRules(params MailRule[] rules) => _store.Current = _store.Current with { Rules = rules };

    private SyncCycleReport Cycle(IReadOnlyList<MessageKey>? newKeys = null, IReadOnlyList<MessageKey>? changed = null, bool success = true) => new()
    {
        AccountId = _account.Id,
        Success = success,
        NewlyDiscovered = newKeys ?? [],
        Changed = changed ?? [],
    };

    private MessageKey AddMessage(string id, string subject, string from = "sender@example.com", bool? isRead = false, long? size = 500,
        string? messageId = null, AccountId? account = null)
    {
        var key = new MessageKey(account ?? _account.Id, id);
        _cache.AddMessage(new MessageSummary
        {
            Key = key,
            Subject = subject,
            From = new MailAddress("Sender", from),
            ReceivedUtc = Start,
            IsRead = isRead,
            SizeBytes = size,
            InternetMessageId = messageId,
        });
        return key;
    }

    [Fact]
    public async Task MarkForDeletion_OnReadOnlyAccount_WithoutAuthorization_MarksLocally_Once()
    {
        _store.Current = _store.Current with { Accounts = [_account with { AccessMode = AccessMode.ReadOnly }] };
        SetRules(Rule("Junk", SubjectContains("win"), [Act(RuleActionKind.MarkForDeletion)]));
        var key = AddMessage("m1", subject: "You win");
        var other = AddMessage("m2", subject: "Lunch");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key, other]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        Assert.Empty(Provider.ExecuteRequests);
        Assert.True((await _cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        Assert.False((await _cache.GetAsync(other, Ct))!.Local.MarkedForDelete);
        Assert.Equal([key], await _cache.GetMarkedForDeleteAsync(Ct));
        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleActionKind.MarkForDeletion, entry.Action);
        Assert.Equal(RuleHistoryOutcome.Executed, entry.Outcome);
        Assert.Equal(RuleHistoryReasons.LocalOnly, entry.Reason);
        // The list is told to refresh so the row appears struck through.
        Assert.Contains(_changes, c => c.Keys.Contains(key));
    }

    [Fact]
    public async Task MarkForDeletion_IsNotRepeated_AfterTheUserUnmarked()
    {
        SetRules(Rule("Junk", SubjectContains("win"), [Act(RuleActionKind.MarkForDeletion)]));
        var key = AddMessage("m1", subject: "You win");
        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        await _cache.SetMarkedForDeleteAsync([key], marked: false, Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);
        await Service.RunAsync(new RuleRunRequest { AccountId = _account.Id, ExecuteServerActions = true }, Ct);

        Assert.False((await _cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        Assert.Single(_ruleStore.History, e => e.Outcome == RuleHistoryOutcome.Executed);
    }

    [Fact]
    public async Task MarkForDeletion_OnAMessageTheUserAlreadyMarked_IsAlreadyApplied()
    {
        SetRules(Rule("Junk", SubjectContains("win"), [Act(RuleActionKind.MarkForDeletion)]));
        var key = AddMessage("m1", subject: "You win");
        await _cache.SetMarkedForDeleteAsync([key], marked: true, Ct);

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);
        await Service.ProcessCycleAsync(Cycle(changed: [key]), Ct);

        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleHistoryOutcome.Skipped, entry.Outcome);
        Assert.Equal(RuleHistoryReasons.AlreadyApplied, entry.Reason);
        Assert.True((await _cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
    }

    [Fact]
    public async Task MarkForDeletion_InSimulation_IsOnlyRecorded()
    {
        SetRules(Rule("Junk", SubjectContains("win"), [Act(RuleActionKind.MarkForDeletion)], mode: RuleExecutionMode.Simulation));
        var key = AddMessage("m1", subject: "You win");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key]), Ct);

        Assert.False((await _cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        var entry = Assert.Single(_ruleStore.History);
        Assert.Equal(RuleHistoryOutcome.Simulated, entry.Outcome);
        Assert.Null(entry.Reason);
    }

    [Fact]
    public async Task MarkForDeletion_IsBlockedByProtect()
    {
        SetRules(
            Rule("White list", SenderIs("friend@example.com"), [Protect()], order: 1),
            Rule("Junk", SubjectContains("offer"), [Act(RuleActionKind.MarkForDeletion)], order: 2));
        var key = AddMessage("m1", subject: "offer", from: "friend@example.com");
        var other = AddMessage("m2", subject: "offer", from: "shop@example.net");

        await Service.ProcessCycleAsync(Cycle(newKeys: [key, other]), Ct);

        Assert.False((await _cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        Assert.True((await _cache.GetAsync(other, Ct))!.Local.MarkedForDelete);
        Assert.Contains(_ruleStore.History, e => e.Message == key && e.Reason == RuleHistoryReasons.Protected);
    }

    private static Func<MessageKey, Stream, long, CancellationToken, Task> WriteRaw(string body) =>
        async (_, destination, max, ct) =>
        {
            var bytes = Encoding.UTF8.GetBytes("Subject: s\r\n\r\n" + body);
            if (bytes.Length > max)
            {
                throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "Too large.");
            }

            await destination.WriteAsync(bytes, ct);
        };

    internal static MailRule Rule(
        string name,
        RuleCondition condition,
        IReadOnlyList<RuleAction> actions,
        RuleExecutionMode mode = RuleExecutionMode.Active,
        bool authorized = false,
        int order = 0,
        bool stop = false,
        Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            Mode = mode,
            DestructiveActionsAuthorized = authorized,
            Order = order,
            StopProcessing = stop,
            Conditions = new RuleConditionGroup { Conditions = [condition] },
            Actions = actions,
        };

    internal static RuleCondition Condition(RuleField field, RuleOperator op, string value) => new() { Field = field, Operator = op, Value = value };

    internal static RuleCondition SubjectContains(string value) => Condition(RuleField.Subject, RuleOperator.Contains, value);

    private static RuleCondition BodyContains(string value) => Condition(RuleField.Body, RuleOperator.Contains, value);

    private static RuleCondition SenderIs(string address) => Condition(RuleField.SenderAddress, RuleOperator.Equals, address);

    internal static RuleAction Act(RuleActionKind kind, string? argument = null) => new() { Kind = kind, Argument = argument };

    internal static RuleAction Highlight(string color) => Act(RuleActionKind.Highlight, color);

    private static RuleAction Category(string name) => Act(RuleActionKind.AssignCategory, name);

    private static RuleAction Trash() => Act(RuleActionKind.MoveToTrash);

    private static RuleAction Protect() => Act(RuleActionKind.Protect);

    private static RuleAction Move(string folder) => Act(RuleActionKind.MoveToFolder, folder);
}
