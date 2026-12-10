using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleEvaluatorLogicTests
{
    private static readonly RuleCondition True = SubjectContains("Quarterly");
    private static readonly RuleCondition False = SubjectContains("Invoice");
    private static readonly RuleCondition Unknown = Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, "0");

    private static RuleEvaluationContext UnknownSizeContext() => Context(Message(m => m with { SizeBytes = null }));

    private static bool GroupMatches(RuleConditionGroup group) =>
        new RuleEvaluator().Evaluate([Rule(group)], UnknownSizeContext()).Matches.Count == 1;

    [Theory]
    [InlineData(RuleGroupMode.All, true, true, true)]
    [InlineData(RuleGroupMode.All, true, false, false)]
    [InlineData(RuleGroupMode.Any, false, true, true)]
    [InlineData(RuleGroupMode.Any, false, false, false)]
    public void Groups_CombineConditions(RuleGroupMode mode, bool first, bool second, bool expected)
    {
        var group = Group(mode, first ? True : False, second ? True : False);
        Assert.Equal(expected, GroupMatches(group));
    }

    [Fact]
    public void ThreeValued_AllWithUnknownAndTrueIsUnknown()
    {
        Assert.False(GroupMatches(Group(RuleGroupMode.All, True, Unknown)));
        Assert.False(GroupMatches(Group(RuleGroupMode.All, True, Unknown) with { Negate = true }));
    }

    [Fact]
    public void ThreeValued_AllWithUnknownAndFalseIsFalse()
    {
        Assert.False(GroupMatches(Group(RuleGroupMode.All, Unknown, False)));
        Assert.True(GroupMatches(Group(RuleGroupMode.All, Unknown, False) with { Negate = true }));
    }

    [Fact]
    public void ThreeValued_AnyWithUnknownAndTrueIsTrue()
    {
        Assert.True(GroupMatches(Group(RuleGroupMode.Any, Unknown, True)));
        Assert.False(GroupMatches(Group(RuleGroupMode.Any, Unknown, True) with { Negate = true }));
    }

    [Fact]
    public void ThreeValued_AnyWithUnknownAndFalseIsUnknown()
    {
        Assert.False(GroupMatches(Group(RuleGroupMode.Any, Unknown, False)));
        Assert.False(GroupMatches(Group(RuleGroupMode.Any, Unknown, False) with { Negate = true }));
    }

    [Fact]
    public void ThreeValued_NegatedUnknownConditionIsUnknown()
    {
        Assert.False(GroupMatches(Group(RuleGroupMode.All, Unknown with { Negate = true })));
        Assert.False(GroupMatches(Group(RuleGroupMode.Any, Unknown with { Negate = true }, False)));
    }

    [Fact]
    public void Negation_OnConditionAndGroup()
    {
        Assert.True(GroupMatches(Group(RuleGroupMode.All, False with { Negate = true })));
        Assert.False(GroupMatches(Group(RuleGroupMode.All, True) with { Negate = true }));
        Assert.True(GroupMatches(Group(RuleGroupMode.Any, False) with { Negate = true }));
    }

    [Fact]
    public void NestedGroups_AreEvaluated()
    {
        // Subject contains Quarterly AND (sender is bob OR NOT(size > 4096))
        var group = new RuleConditionGroup
        {
            Mode = RuleGroupMode.All,
            Conditions = [True],
            Groups =
            [
                new RuleConditionGroup
                {
                    Mode = RuleGroupMode.Any,
                    Conditions = [Condition(RuleField.SenderAddress, RuleOperator.StartsWith, "bob")],
                    Groups = [Group(RuleGroupMode.All, Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, "4096")) with { Negate = true }],
                },
            ],
        };

        Assert.Single(new RuleEvaluator().Evaluate([Rule(group)], Context()).Matches);

        var bigMessage = Context(Message(m => m with { SizeBytes = 10_000 }));
        Assert.Empty(new RuleEvaluator().Evaluate([Rule(group)], bigMessage).Matches);
    }

    [Fact]
    public void RuleWithoutAnyCondition_NeverMatches()
    {
        var empty = Rule(new RuleConditionGroup());
        var emptyNested = Rule(new RuleConditionGroup { Groups = [new RuleConditionGroup(), new RuleConditionGroup { Mode = RuleGroupMode.Any }] });
        var negatedEmpty = Rule(new RuleConditionGroup { Negate = true, Mode = RuleGroupMode.Any });

        var result = new RuleEvaluator().Evaluate([empty, emptyNested, negatedEmpty], Context());
        Assert.Empty(result.Matches);
        Assert.Empty(result.EffectiveActions);
    }

    [Fact]
    public void EmptyNestedGroups_UseVacuousTruthWhenRuleHasConditions()
    {
        var allEmpty = new RuleConditionGroup { Conditions = [True], Groups = [new RuleConditionGroup { Mode = RuleGroupMode.All }] };
        var anyEmpty = new RuleConditionGroup { Conditions = [True], Groups = [new RuleConditionGroup { Mode = RuleGroupMode.Any }] };
        Assert.True(GroupMatches(allEmpty));
        Assert.False(GroupMatches(anyEmpty));
    }

    [Fact]
    public void Depth_BeyondLimitIsUnknownWithWarning()
    {
        var evaluator = new RuleEvaluator(new RuleEvaluatorOptions { MaxConditionDepth = 2 });
        var depth3 = new RuleConditionGroup
        {
            Mode = RuleGroupMode.Any,
            Groups = [new RuleConditionGroup { Groups = [Group(RuleGroupMode.All, True)] }],
        };

        var result = evaluator.Evaluate([Rule(depth3), Rule(depth3 with { Negate = true })], Context());
        Assert.Empty(result.Matches);
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.DepthExceeded);

        var depth2 = new RuleConditionGroup { Groups = [Group(RuleGroupMode.All, True)] };
        Assert.Single(evaluator.Evaluate([Rule(depth2)], Context()).Matches);
    }

    [Fact]
    public void Depth_DeepTreeDoesNotOverflowAndDeepTrueBranchCannotRescueAll()
    {
        var group = Group(RuleGroupMode.All, True);
        for (var i = 0; i < 5_000; i++)
        {
            group = new RuleConditionGroup { Groups = [group] };
        }

        var result = new RuleEvaluator().Evaluate([Rule(group)], Context());
        Assert.Empty(result.Matches);
    }

    [Fact]
    public void DisabledRules_AreIgnored()
    {
        var rule = Rule(True) with { IsEnabled = false };
        Assert.Empty(new RuleEvaluator().Evaluate([rule], Context()).Matches);
    }

    [Fact]
    public void Ordering_ByOrderThenIdRegardlessOfInputOrder()
    {
        var idA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var idB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var first = Rule(True, order: 1, id: idB, name: "first");
        var second = Rule(True, order: 2, id: idA, name: "second");
        var tieA = Rule(True, order: 5, id: idA, name: "tieA");
        var tieB = Rule(True, order: 5, id: idB, name: "tieB");

        var result = new RuleEvaluator().Evaluate([tieB, second, tieA, first], Context());
        Assert.Equal(["first", "second", "tieA", "tieB"], result.Matches.Select(m => m.Rule.Name));
    }

    [Fact]
    public void StopProcessing_StopsAfterMatchingActiveRule()
    {
        var nonMatchingStop = Rule(False, order: 0, stopProcessing: true, name: "nonmatching");
        var stopper = Rule(True, order: 1, stopProcessing: true, actions: [Highlight("#111111")], name: "stopper");
        var later = Rule(True, order: 2, actions: [Highlight("#222222")], name: "later");

        var result = new RuleEvaluator().Evaluate([later, stopper, nonMatchingStop], Context());
        Assert.Equal(["stopper"], result.Matches.Select(m => m.Rule.Name));
        Assert.Equal("#111111", Assert.Single(result.EffectiveActions).Argument);
    }

    [Fact]
    public void StopProcessing_OfSimulationRuleDoesNotStopLaterRules()
    {
        var simulatedStop = Rule(True, order: 1, mode: RuleExecutionMode.Simulation, stopProcessing: true, name: "sim");
        var later = Rule(True, order: 2, name: "later");

        var result = new RuleEvaluator().Evaluate([simulatedStop, later], Context());
        Assert.Equal(["sim", "later"], result.Matches.Select(m => m.Rule.Name));
        Assert.Contains(result.Warnings, w => w.Kind == RuleWarningKind.SimulatedStopProcessing && w.RuleName == "sim");
    }

    [Fact]
    public void AccountScope_FiltersRules()
    {
        var scopedHere = Rule(True, name: "here") with { AccountScope = [RuleTestData.Account] };
        var scopedElsewhere = Rule(True, name: "elsewhere") with { AccountScope = [OtherAccount] };
        var unscoped = Rule(True, name: "all");

        var result = new RuleEvaluator().Evaluate([scopedHere, scopedElsewhere, unscoped], Context());
        Assert.Equal(["all", "here"], result.Matches.Select(m => m.Rule.Name).Order());
    }

    [Fact]
    public void Evaluate_NoRulesReturnsEmptyResult()
    {
        var result = new RuleEvaluator().Evaluate([], Context());
        Assert.Empty(result.Matches);
        Assert.Empty(result.EffectiveActions);
        Assert.False(result.IsProtected);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Evaluate_NullArgumentsThrow()
    {
        var evaluator = new RuleEvaluator();
        Assert.Throws<ArgumentNullException>(() => evaluator.Evaluate(null!, Context()));
        Assert.Throws<ArgumentNullException>(() => evaluator.Evaluate([], null!));
    }

    [Fact]
    public void Evaluate_IsDeterministicAcrossRepeatedCalls()
    {
        var evaluator = new RuleEvaluator();
        IReadOnlyList<MailRule> rules = [Rule(True, order: 2), Rule(Unknown, order: 1), Rule(False, order: 0)];
        var context = UnknownSizeContext();

        var first = evaluator.Evaluate(rules, context);
        var second = evaluator.Evaluate(rules, context);
        Assert.Equal(first.Matches.Select(m => m.Rule.Id), second.Matches.Select(m => m.Rule.Id));
        Assert.Equal(first.EffectiveActions, second.EffectiveActions);
        Assert.Equal(first.Warnings, second.Warnings);
    }
}
