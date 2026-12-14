using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.Rules;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The rules window: list, saving, unsaved-changes prompt, ordering, import/export, test panel and history.</summary>
public sealed class RulesViewModelTests : IDisposable
{
    private readonly AccountSettings _personal = MainViewModelFixture.Account("Personal");
    private readonly AccountSettings _readOnly = MainViewModelFixture.Account("Shared", AccessMode.ReadOnly);
    private readonly InMemoryConfigurationStore _store = new();
    private readonly ConfigurationUpdater _configuration;
    private readonly IAccountService _accounts = Substitute.For<IAccountService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IPopManRulePasteLauncher _paste = Substitute.For<IPopManRulePasteLauncher>();
    private readonly IMailProviderRegistry _providers = Substitute.For<IMailProviderRegistry>();
    private readonly IRuleProcessingService _processing = Substitute.For<IRuleProcessingService>();
    private readonly IRuleHistoryStore _history = Substitute.For<IRuleHistoryStore>();
    private readonly JsonRuleTransferService _transfer = new(TimeProvider.System);

    public RulesViewModelTests()
    {
        _configuration = new ConfigurationUpdater(_store);
        _accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<AccountSettings>>([_personal, _readOnly]));
        _providers.AcquireProvider(Arg.Any<AccountSettings>()).Returns(_ =>
        {
            var provider = Substitute.For<IMailProvider>();
            provider.Capabilities.Returns(ProviderCapabilities.ReportSpam);
            return new MailProviderLease(provider);
        });
    }

    public void Dispose() => _configuration.Dispose();

    private static MailRule Rule(string name, int order, params RuleAction[] actions) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Order = order,
        Conditions = new RuleConditionGroup
        {
            Conditions = [new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = name }],
        },
        Actions = actions.Length == 0 ? [new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#2E7D32" }] : actions,
    };

    private async Task<RulesViewModel> CreateAsync(params MailRule[] rules)
    {
        _store.Current = new AppConfiguration { Accounts = [_personal, _readOnly], Rules = rules };
        var vm = new RulesViewModel(
            _configuration, _accounts, _dialogs, _transfer, _paste, _providers, NullLogger<RulesViewModel>.Instance, _processing, _history,
            TimeProvider.System);
        await vm.LoadAsync(TestContext.Current.CancellationToken);
        return vm;
    }

    [Fact]
    public async Task Rules_load_in_their_stored_order_with_the_first_selected()
    {
        var vm = await CreateAsync(Rule("Second", 1), Rule("First", 0));
        Assert.Equal(["First", "Second"], vm.Items.Select(i => i.Name));
        Assert.Same(vm.Items[0], vm.SelectedItem);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Equal(25, vm.DestructiveCap);
    }

    [Fact]
    public async Task A_new_rule_is_saved_in_simulation_at_the_end_and_triggers_a_recompute()
    {
        var vm = await CreateAsync(Rule("Existing", 0));
        Assert.True(await vm.StartNewRuleAsync(seed: null));
        var editor = vm.SelectedItem!;
        Assert.True(editor.IsNew);
        Assert.False(editor.IsActiveMode);
        editor.Conditions[0].Value = "boss@example.com";
        editor.Flag = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(editor.IsNew);
        Assert.False(vm.HasUnsavedChanges);
        var stored = _store.Current.Rules.Single(r => r.Id == editor.Id);
        Assert.Equal(RuleExecutionMode.Simulation, stored.Mode);
        Assert.Equal(1, stored.Order);
        Assert.Equal(Strings.Rules_Saved, vm.StatusText);
        _processing.Received(1).RequestRecompute();
    }

    [Fact]
    public async Task An_invalid_rule_is_not_saved()
    {
        var vm = await CreateAsync(Rule("Existing", 0));
        vm.SelectedItem!.Name = string.Empty;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.IsError);
        Assert.Equal(Strings.Rules_FixProblems, vm.StatusText);
        Assert.Equal("Existing", Assert.Single(_store.Current.Rules).Name);
        _processing.DidNotReceive().RequestRecompute();
    }

    [Fact]
    public async Task Leaving_an_edited_rule_asks_and_cancel_keeps_the_edits()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Cancel);
        var vm = await CreateAsync(Rule("First", 0), Rule("Second", 1));
        vm.SelectedItem!.Name = "Edited";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Same(vm.Items[0], vm.SelectedItem);
        Assert.Equal("Edited", vm.SelectedItem!.Name);
        Assert.True(vm.HasUnsavedChanges);
        await _dialogs.Received(1).AskUnsavedChangesAsync(Strings.Unsaved_Title, Arg.Is<string>(m => m.Contains("Edited", StringComparison.Ordinal)));
        Assert.Equal("First", _store.Current.Rules.Single(r => r.Order == 0).Name);
    }

    [Fact]
    public async Task Leaving_an_edited_rule_with_save_stores_it_and_moves_on()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Save);
        var vm = await CreateAsync(Rule("First", 0), Rule("Second", 1));
        vm.SelectedItem!.Name = "Edited";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;

        Assert.Same(vm.Items[1], vm.SelectedItem);
        Assert.Equal("Edited", _store.Current.Rules.Single(r => r.Order == 0).Name);
    }

    [Fact]
    public async Task Leaving_an_edited_rule_with_discard_reverts_it_and_drops_a_new_one()
    {
        _dialogs.AskUnsavedChangesAsync(default!, default!).ReturnsForAnyArgs(UnsavedChangesChoice.Discard);
        var vm = await CreateAsync(Rule("First", 0), Rule("Second", 1));
        vm.SelectedItem!.Name = "Edited";

        vm.ListSelectedItem = vm.Items[1];
        await vm.PendingNavigation;
        Assert.Same(vm.Items[1], vm.SelectedItem);
        Assert.Equal("First", vm.Items[0].Name);
        Assert.False(vm.Items[0].IsDirty);

        await vm.StartNewRuleAsync(seed: null);
        Assert.Equal(3, vm.Items.Count);
        Assert.True(await vm.ConfirmLeaveAsync());
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, _store.Current.Rules.Count);
    }

    [Fact]
    public async Task Moving_a_rule_stores_the_new_order_of_all_rules()
    {
        var vm = await CreateAsync(Rule("A", 0), Rule("B", 1), Rule("C", 2));
        vm.SelectedItem = vm.Items[2];
        Assert.False(vm.MoveDownCommand.CanExecute(null));

        await vm.MoveUpCommand.ExecuteAsync(null);

        Assert.Equal(["A", "C", "B"], vm.Items.Select(i => i.Name));
        Assert.Equal(["A", "C", "B"], _store.Current.Rules.OrderBy(r => r.Order).Select(r => r.Name));
        Assert.Equal([0, 1, 2], _store.Current.Rules.OrderBy(r => r.Order).Select(r => r.Order));
        Assert.Equal(Strings.Rules_OrderSaved, vm.StatusText);
    }

    [Fact]
    public async Task The_enable_checkbox_is_stored_at_once_without_touching_other_edits()
    {
        var vm = await CreateAsync(Rule("A", 0));
        var item = vm.Items[0];
        item.Name = "Pending rename";

        item.IsEnabled = false;
        await vm.PendingEnabledSave;

        var stored = Assert.Single(_store.Current.Rules);
        Assert.False(stored.IsEnabled);
        Assert.Equal("A", stored.Name);
        Assert.True(item.IsDirty); // the rename is still unsaved
        Assert.Equal(Strings.Rules_Disabled, vm.StatusText);
    }

    [Fact]
    public async Task Duplicate_creates_an_unsaved_simulation_copy_without_authorization()
    {
        var trash = new RuleAction { Kind = RuleActionKind.MoveToTrash };
        var source = Rule("Spam", 0, trash) with { Mode = RuleExecutionMode.Active, DestructiveActionsAuthorized = true };
        var vm = await CreateAsync(source);

        await vm.DuplicateCommand.ExecuteAsync(null);

        var copy = vm.SelectedItem!;
        Assert.True(copy.IsNew);
        Assert.NotEqual(source.Id, copy.Id);
        var rule = copy.BuildRule();
        Assert.Equal(RuleExecutionMode.Simulation, rule.Mode);
        Assert.False(rule.DestructiveActionsAuthorized);
        Assert.Single(_store.Current.Rules);
    }

    [Fact]
    public async Task Deleting_a_saved_rule_asks_first()
    {
        var vm = await CreateAsync(Rule("A", 0), Rule("B", 1));
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal(2, _store.Current.Rules.Count);

        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal("B", Assert.Single(_store.Current.Rules).Name);
        Assert.Equal("B", vm.SelectedItem!.Name);
    }

    [Fact]
    public async Task A_rule_from_a_message_matches_its_sender_and_subject_for_its_account()
    {
        var vm = await CreateAsync();
        Assert.True(await vm.StartNewRuleAsync(new RuleSeed(_personal.Id, "alerts@example.com", "Weekly digest")));

        var rule = vm.SelectedItem!.BuildRule();
        Assert.Equal([_personal.Id], rule.AccountScope);
        Assert.Contains(rule.Conditions.Conditions, c => c.Field == RuleField.SenderAddress && c.Operator == RuleOperator.Equals && c.Value == "alerts@example.com");
        Assert.Contains(rule.Conditions.Conditions, c => c.Field == RuleField.Subject && c.Operator == RuleOperator.Contains && c.Value == "Weekly digest");
        Assert.Equal(RuleExecutionMode.Simulation, rule.Mode);
        Assert.True(vm.SelectedItem.Revalidate());
    }

    [Fact]
    public async Task Exported_rules_import_again_as_safe_copies()
    {
        var trash = new RuleAction { Kind = RuleActionKind.MoveToTrash };
        var active = Rule("Phishing", 0, trash, new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#C62828" })
            with { Mode = RuleExecutionMode.Active, DestructiveActionsAuthorized = true, AccountScope = [_personal.Id] };
        var vm = await CreateAsync(active, Rule("Invoices", 1));
        byte[]? exported = null;
        _dialogs.SaveFileAsync(default!, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            exported = call.ArgAt<ReadOnlyMemory<byte>>(3).ToArray();
            return Task.FromResult(true);
        });

        await vm.ExportCommand.ExecuteAsync(null);
        Assert.NotNull(exported);
        Assert.Equal(UiCulture.Format(Strings.Rules_Exported, 2), vm.StatusText);

        using var stream = new MemoryStream(exported);
        var result = await _transfer.ImportAsync(stream, [.. _store.Current.Rules.Select(r => r.Id)], [_personal, _readOnly], TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Rules.Count);
        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);

        await vm.ImportResultAsync(result);

        Assert.Equal(4, _store.Current.Rules.Count);
        var imported = _store.Current.Rules.Where(r => r.Id != active.Id && r.Name == "Phishing").Single();
        Assert.Equal(RuleExecutionMode.Simulation, imported.Mode);
        Assert.False(imported.DestructiveActionsAuthorized);
        Assert.Equal([_personal.Id], imported.AccountScope);
        Assert.Equal(active.Conditions.Conditions[0].Value, imported.Conditions.Conditions[0].Value);
        Assert.Equal(4, _store.Current.Rules.Select(r => r.Id).Distinct().Count());
        Assert.Equal([0, 1, 2, 3], _store.Current.Rules.Select(r => r.Order).Order());
        Assert.Equal(imported.Id, vm.SelectedItem!.Id);
    }

    [Fact]
    public async Task An_unreadable_import_file_shows_what_is_wrong_and_adds_nothing()
    {
        var vm = await CreateAsync(Rule("A", 0));
        using var stream = new MemoryStream("{ not json"u8.ToArray());
        var result = await _transfer.ImportAsync(stream, [], [_personal], TestContext.Current.CancellationToken);

        await vm.ImportResultAsync(result);

        await _dialogs.Received(1).ShowMessageAsync(Strings.Rules_ImportTitle, Arg.Is<string>(m => m.StartsWith(Strings.Rules_ImportNothing, StringComparison.Ordinal)));
        Assert.Single(_store.Current.Rules);
    }

    [Fact]
    public async Task Pasted_PopMan_rules_are_added_in_simulation()
    {
        var vm = await CreateAsync();
        var converter = new PopManRuleTextConverter();
        var conversion = converter.ConvertPopManRules("Subject contains \"Invoice\" -> Color(#F9A825), Delete", [_personal]);
        _paste.ShowAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<MailRule>>([.. conversion.Rules.Select(d => d.Rule)]));

        await vm.PastePopManCommand.ExecuteAsync(null);

        var rule = Assert.Single(_store.Current.Rules);
        Assert.Equal(RuleExecutionMode.Simulation, rule.Mode);
        Assert.False(rule.DestructiveActionsAuthorized);
        Assert.Contains(rule.Actions, a => a.Kind == RuleActionKind.Highlight);
        Assert.Equal(UiCulture.Format(Strings.Rules_Added, 1), vm.StatusText);
    }

    [Fact]
    public async Task The_test_panel_simulates_the_unsaved_rule_and_describes_the_effect()
    {
        var vm = await CreateAsync(Rule("Spam", 0, new RuleAction { Kind = RuleActionKind.MoveToTrash }));
        var editor = vm.SelectedItem!;
        editor.IsEnabled = false;
        await vm.PendingEnabledSave;
        editor.Name = "Unsaved name";
        IReadOnlyList<MailRule>? simulated = null;
        RuleSimulationRequest? request = null;
        _processing.SimulateAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call =>
        {
            simulated = call.ArgAt<IReadOnlyList<MailRule>>(0);
            request = call.ArgAt<RuleSimulationRequest>(1);
            var rule = simulated[0];
            var match = new RuleMatch(rule, [], IsSimulation: true);
            var key = new MessageKey(_personal.Id, "1");
            return Task.FromResult(new RuleSimulationResult(
                40,
                [new RuleSimulationItem(key, "Spam offer", new RuleEvaluationResult([match], [], false, []))],
                []));
        });
        vm.Test.SelectedAccount = vm.Test.AccountOptions.Single(o => o.Value == _personal.Id);

        await vm.Test.RunCommand.ExecuteAsync(null);

        var rule = Assert.Single(simulated!);
        Assert.Equal("Unsaved name", rule.Name);
        Assert.True(rule.IsEnabled); // a disabled rule is tested as if enabled
        Assert.Equal(_personal.Id, request!.AccountId);
        Assert.Equal(RuleSimulationRequest.MaxMessagesLimit, request.MaxMessages);
        var item = Assert.Single(vm.Test.Results);
        Assert.Equal("Spam offer", item.Subject);
        Assert.Contains(Strings.RuleHistory_Reason_NotAuthorized, item.EffectText, StringComparison.Ordinal);
        Assert.Equal(UiCulture.Format(Strings.RuleTest_Summary, 1, 40), vm.Test.SummaryText);
        Assert.False(vm.Test.IsError);
    }

    [Fact]
    public async Task A_running_test_is_cancelled_when_another_rule_is_selected()
    {
        var vm = await CreateAsync(Rule("A", 0), Rule("B", 1));
        CancellationToken observed = default;
        var started = new TaskCompletionSource();
        _processing.SimulateAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(async call =>
        {
            observed = call.ArgAt<CancellationToken>(2);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, observed);
            return new RuleSimulationResult(0, [], []);
        });

        var run = vm.Test.RunCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(observed.CanBeCanceled);
        vm.Test.Reset();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(observed.IsCancellationRequested);
        Assert.False(vm.Test.IsRunning);
        Assert.False(vm.Test.IsError);
        Assert.Empty(vm.Test.Results);
    }

    [Fact]
    public async Task The_test_panel_reports_a_failed_simulation()
    {
        var vm = await CreateAsync(Rule("A", 0));
        _processing.SimulateAsync(default!, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs<Task<RuleSimulationResult>>(_ => throw new InvalidOperationException("boom"));

        await vm.Test.RunCommand.ExecuteAsync(null);

        Assert.True(vm.Test.IsError);
        Assert.Equal(Strings.RuleTest_Failed, vm.Test.SummaryText);
    }

    [Fact]
    public void Describe_effect_distinguishes_simulation_read_only_and_would_run()
    {
        var flag = new RuleAction { Kind = RuleActionKind.Flag };
        var rule = Rule("Flagged", 0, flag) with { Mode = RuleExecutionMode.Active };
        var active = new RuleMatch(rule, [flag], IsSimulation: false);

        Assert.Contains(Strings.RuleTest_WouldRun, RuleTestViewModel.DescribeEffect(rule, active, _personal), StringComparison.Ordinal);
        Assert.Contains(Strings.RuleHistory_Reason_ReadOnlyAccount, RuleTestViewModel.DescribeEffect(rule, active, _readOnly), StringComparison.Ordinal);
        Assert.Contains(Strings.RuleTest_SimulationOnly, RuleTestViewModel.DescribeEffect(rule, active with { IsSimulation = true }, _personal), StringComparison.Ordinal);

        // "Mark read" on a read-only POP3 account is applied locally, not skipped.
        var markRead = new RuleAction { Kind = RuleActionKind.MarkRead };
        var readRule = Rule("Read", 0, markRead) with { Mode = RuleExecutionMode.Active };
        var pop3ReadOnly = _readOnly with { Protocol = MailProtocol.Pop3 };
        var readEffect = RuleTestViewModel.DescribeEffect(readRule, new RuleMatch(readRule, [markRead], IsSimulation: false), pop3ReadOnly);
        Assert.Contains(Strings.RuleHistory_Reason_LocalOnly, readEffect, StringComparison.Ordinal);
        Assert.DoesNotContain(Strings.RuleHistory_Reason_ReadOnlyAccount, readEffect, StringComparison.Ordinal);

        // Silencing and the rule sound of a simulation rule are not applied either.
        var quiet = new MailRule { Id = Guid.NewGuid(), Name = "Quiet", Actions = [new RuleAction { Kind = RuleActionKind.SuppressNotification }] };
        Assert.Contains(Strings.RuleTest_SimulationOnly, RuleTestViewModel.DescribeEffect(quiet, new RuleMatch(quiet, quiet.Actions, true), _personal), StringComparison.Ordinal);
        Assert.DoesNotContain(Strings.RuleTest_SimulationOnly, RuleTestViewModel.DescribeEffect(quiet, new RuleMatch(quiet, quiet.Actions, false), _personal), StringComparison.Ordinal);

        var highlight = new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#2E7D32" };
        var local = Rule("Local", 0, highlight);
        Assert.Equal(UiCulture.Format(Strings.RuleAction_HighlightFormat, "#2E7D32"), RuleTestViewModel.DescribeEffect(local, new RuleMatch(local, [highlight], true), _readOnly));
    }

    [Fact]
    public async Task History_lists_the_selected_rule_and_clears_after_confirmation()
    {
        var vm = await CreateAsync(Rule("A", 0));
        var ruleId = vm.SelectedItem!.Id;
        RuleHistoryQuery? query = null;
        _history.QueryAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call =>
        {
            query = call.ArgAt<RuleHistoryQuery>(0);
            return Task.FromResult<IReadOnlyList<RuleHistoryEntry>>(
            [
                new RuleHistoryEntry
                {
                    TimeUtc = DateTimeOffset.UtcNow,
                    RuleId = ruleId,
                    RuleName = "A",
                    Message = new MessageKey(_personal.Id, "1"),
                    Action = RuleActionKind.MoveToTrash,
                    Outcome = RuleHistoryOutcome.Skipped,
                    Reason = RuleHistoryReasons.NotAuthorized,
                    Subject = "Offer",
                },
            ]);
        });

        vm.SelectedTabIndex = 2;
        await vm.History.LastRefresh;

        Assert.Equal(ruleId, query!.RuleId);
        var entry = Assert.Single(vm.History.Entries);
        Assert.Equal(Strings.RuleHistory_Outcome_Skipped, entry.OutcomeText);
        Assert.Equal(UiCulture.Capitalize(Strings.RuleHistory_Reason_NotAuthorized), entry.ReasonText);
        Assert.Equal("Personal", entry.AccountName);

        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);
        await vm.History.ClearCommand.ExecuteAsync(null);
        await _history.DidNotReceiveWithAnyArgs().ClearAsync(default, TestContext.Current.CancellationToken);

        _dialogs.ConfirmAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        await vm.History.ClearCommand.ExecuteAsync(null);
        await _history.Received(1).ClearAsync(ruleId, Arg.Any<CancellationToken>());
    }
}
