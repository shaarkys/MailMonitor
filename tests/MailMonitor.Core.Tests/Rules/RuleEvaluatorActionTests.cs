using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleEvaluatorActionTests
{
    private static readonly RuleCondition True = SubjectContains("Quarterly");

    private static RuleEvaluationResult Evaluate(params MailRule[] rules) => new RuleEvaluator().Evaluate(rules, Context());

    [Fact]
    public void SimulationRule_IsReportedButContributesNoEffectiveActions()
    {
        var rule = Rule(True, mode: RuleExecutionMode.Simulation, actions: [Highlight(), Trash()], authorized: true);

        var result = Evaluate(rule);

        var match = Assert.Single(result.Matches);
        Assert.True(match.IsSimulation);
        Assert.Equal([RuleActionKind.Highlight, RuleActionKind.MoveToTrash], match.Actions.Select(a => a.Kind));
        Assert.Empty(result.EffectiveActions);
    }

    [Fact]
    public void UndefinedMode_IsTreatedAsSimulation()
    {
        var rule = Rule(True, mode: (RuleExecutionMode)42);
        var result = Evaluate(rule);
        Assert.True(Assert.Single(result.Matches).IsSimulation);
        Assert.Empty(result.EffectiveActions);
    }

    [Fact]
    public void ActiveRule_ContributesEffectiveActionsInRuleOrder()
    {
        var first = Rule(True, order: 1, actions: [Highlight("#000001"), new RuleAction { Kind = RuleActionKind.SuppressNotification }]);
        var second = Rule(True, order: 2, actions: [new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = "news" }]);

        var result = Evaluate(second, first);

        Assert.Equal(
            [RuleActionKind.Highlight, RuleActionKind.SuppressNotification, RuleActionKind.AssignCategory],
            result.EffectiveActions.Select(a => a.Kind));
        Assert.All(result.Matches, m => Assert.False(m.IsSimulation));
    }

    [Fact]
    public void DestructiveAction_WithoutAuthorizationIsDroppedWithWarning()
    {
        var rule = Rule(True, authorized: false, actions: [Highlight(), Trash()]);

        var result = Evaluate(rule);

        Assert.Equal([RuleActionKind.Highlight], result.EffectiveActions.Select(a => a.Kind));
        Assert.Equal([RuleActionKind.Highlight], Assert.Single(result.Matches).Actions.Select(a => a.Kind));
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.DestructiveActionNotAuthorized && w.RuleId == rule.Id);
    }

    [Fact]
    public void DestructiveAction_WithAuthorizationIsEffective()
    {
        var result = Evaluate(Rule(True, authorized: true, actions: [Trash()]));
        Assert.Equal(RuleActionKind.MoveToTrash, Assert.Single(result.EffectiveActions).Kind);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void NonDestructiveServerActions_DoNotNeedAuthorization()
    {
        var actions = new[] { new RuleAction { Kind = RuleActionKind.Flag }, new RuleAction { Kind = RuleActionKind.MarkRead } };
        var result = Evaluate(Rule(True, authorized: false, actions: actions));
        Assert.Equal(2, result.EffectiveActions.Count);
    }

    [Fact]
    public void Protect_InEarlierActiveRuleBlocksDestructiveActionsOfLaterRules()
    {
        var protect = Rule(True, order: 1, actions: [Protect()], name: "whitelist");
        var trash = Rule(True, order: 2, authorized: true, actions: [Trash(), Highlight()], name: "trash");

        var result = Evaluate(trash, protect);

        Assert.True(result.IsProtected);
        Assert.Equal([RuleActionKind.Protect, RuleActionKind.Highlight], result.EffectiveActions.Select(a => a.Kind));
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.DestructiveActionProtected && w.RuleName == "trash");
    }

    [Fact]
    public void Protect_InSameRuleBlocksItsOwnDestructiveActions()
    {
        var result = Evaluate(Rule(True, authorized: true, actions: [Trash(), Protect()]));
        Assert.True(result.IsProtected);
        Assert.Equal([RuleActionKind.Protect], result.EffectiveActions.Select(a => a.Kind));
    }

    [Fact]
    public void MarkForDeletion_IsLocal_AndNeedsNoAuthorization()
    {
        var mark = new RuleAction { Kind = RuleActionKind.MarkForDeletion };
        Assert.False(mark.IsDestructive);
        Assert.False(mark.ChangesServerState);
        Assert.True(mark.IsExecutedPerMessage);

        var result = Evaluate(Rule(True, authorized: false, actions: [mark]));

        Assert.Equal(RuleActionKind.MarkForDeletion, Assert.Single(result.EffectiveActions).Kind);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void MarkForDeletion_IsDroppedForAProtectedMessage()
    {
        var protect = Rule(True, order: 1, actions: [Protect()]);
        var mark = Rule(True, order: 2, actions: [new RuleAction { Kind = RuleActionKind.MarkForDeletion }, Highlight()]);

        var result = Evaluate(mark, protect);

        Assert.Equal([RuleActionKind.Protect, RuleActionKind.Highlight], result.EffectiveActions.Select(a => a.Kind));
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.DestructiveActionProtected && w.RuleId == mark.Id);
    }

    [Fact]
    public void Protect_InLaterRuleDoesNotRetractEarlierDestructiveAction()
    {
        var trash = Rule(True, order: 1, authorized: true, actions: [Trash()]);
        var protect = Rule(True, order: 2, actions: [Protect()]);

        var result = Evaluate(protect, trash);

        Assert.True(result.IsProtected);
        Assert.Equal([RuleActionKind.MoveToTrash, RuleActionKind.Protect], result.EffectiveActions.Select(a => a.Kind));
    }

    [Fact]
    public void Protect_InSimulationRuleDoesNotProtect()
    {
        var protect = Rule(True, order: 1, mode: RuleExecutionMode.Simulation, actions: [Protect()]);
        var trash = Rule(True, order: 2, authorized: true, actions: [Trash()]);

        var result = Evaluate(protect, trash);

        Assert.False(result.IsProtected);
        Assert.Equal(RuleActionKind.MoveToTrash, Assert.Single(result.EffectiveActions).Kind);
    }

    [Fact]
    public void Protect_FromNonMatchingRuleDoesNotProtect()
    {
        var protect = Rule(SubjectContains("nomatch"), order: 1, actions: [Protect()]);
        var trash = Rule(True, order: 2, authorized: true, actions: [Trash()]);

        var result = Evaluate(protect, trash);

        Assert.False(result.IsProtected);
        Assert.Single(result.EffectiveActions);
    }

    [Fact]
    public void SimulationMatch_ShowsProtectedDestructiveActionsAsBlocked()
    {
        var protect = Rule(True, order: 1, actions: [Protect()]);
        var simulatedTrash = Rule(True, order: 2, mode: RuleExecutionMode.Simulation, authorized: true, actions: [Trash()]);

        var result = Evaluate(protect, simulatedTrash);

        Assert.Empty(result.Matches.Single(m => m.IsSimulation).Actions);
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.DestructiveActionProtected);
    }

    [Fact]
    public void OnlyFirstDestructiveActionIsEffective()
    {
        var first = Rule(True, order: 1, authorized: true, actions: [Move("Archive"), Trash()]);
        var second = Rule(True, order: 2, authorized: true, actions: [new RuleAction { Kind = RuleActionKind.ReportSpam }]);

        var result = Evaluate(first, second);

        var destructive = Assert.Single(result.EffectiveActions, a => a.IsDestructive);
        Assert.Equal(RuleActionKind.MoveToFolder, destructive.Kind);
        Assert.Equal(2, result.Warnings.Count(w => w.Kind == RuleWarningKind.ConflictingDestructiveAction));
    }

    [Fact]
    public void SimulationDestructiveAction_DoesNotConsumeTheActiveDestructiveSlot()
    {
        var simulated = Rule(True, order: 1, mode: RuleExecutionMode.Simulation, authorized: true, actions: [Trash()]);
        var active = Rule(True, order: 2, authorized: true, actions: [Move("Archive")]);

        var result = Evaluate(simulated, active);

        Assert.Equal(RuleActionKind.MoveToFolder, Assert.Single(result.EffectiveActions).Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MoveToFolder_WithoutTargetIsDroppedWithWarning(string? folder)
    {
        var result = Evaluate(Rule(True, authorized: true, actions: [Move(folder)]));
        Assert.Empty(result.EffectiveActions);
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.InvalidAction);
    }

    [Fact]
    public void UndefinedActionKind_IsDroppedWithWarning()
    {
        var result = Evaluate(Rule(True, actions: [new RuleAction { Kind = (RuleActionKind)77 }, Highlight()]));
        Assert.Equal([RuleActionKind.Highlight], result.EffectiveActions.Select(a => a.Kind));
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.InvalidAction);
    }

    [Fact]
    public void StopProcessing_PreventsLaterDestructiveRules()
    {
        var stop = Rule(True, order: 1, stopProcessing: true);
        var trash = Rule(True, order: 2, authorized: true, actions: [Trash()]);

        var result = Evaluate(stop, trash);

        Assert.DoesNotContain(result.EffectiveActions, a => a.IsDestructive);
    }

    [Fact]
    public void Warnings_DoNotContainMessageContent()
    {
        var context = Context(Message(m => m with { Subject = "SECRET-SUBJECT aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!" }), body: "SECRET-BODY");
        var rules = new[]
        {
            Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(a+)+$")),
            Rule(Condition(RuleField.Subject, RuleOperator.Regex, "([")),
            Rule(True, actions: [Trash()]),
        };

        var result = new RuleEvaluator().Evaluate(rules, context);

        Assert.NotEmpty(result.Warnings);
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("SECRET", StringComparison.Ordinal));
    }
}
