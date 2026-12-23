using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleValidatorAndSafetyTests
{
    private static readonly RuleCondition Valid = SubjectContains("report");

    [Fact]
    public void Validate_ValidRuleHasNoProblems()
    {
        var rule = Rule(Group(
            RuleGroupMode.All,
            Valid,
            Condition(RuleField.SizeBytes, RuleOperator.GreaterThan, "1000"),
            Condition(RuleField.Header, RuleOperator.Regex, "^yes$", headerName: "X-Spam-Flag"),
            Condition(RuleField.IsRead, RuleOperator.IsFalse),
            Condition(RuleField.Subject, RuleOperator.Wildcard, "(*)[?]")));

        Assert.Empty(RuleValidator.Validate(rule));
    }

    [Fact]
    public void Validate_InvalidRegex()
    {
        var problems = RuleValidator.Validate(Rule(Condition(RuleField.Subject, RuleOperator.Regex, "([")));
        Assert.Contains(problems, p => p.Contains("invalid regular expression", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_TooLongPattern()
    {
        var options = new RuleEvaluatorOptions { MaxPatternLength = 3 };
        var problems = RuleValidator.Validate(Rule(Condition(RuleField.Subject, RuleOperator.Wildcard, "abcd")), options);
        Assert.Contains(problems, p => p.Contains("longer than 3", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RuleField.Subject, RuleOperator.GreaterThan)]
    [InlineData(RuleField.SizeBytes, RuleOperator.Contains)]
    [InlineData(RuleField.HasAttachments, RuleOperator.Equals)]
    [InlineData(RuleField.Body, RuleOperator.IsTrue)]
    public void Validate_OperatorFieldMismatch(RuleField field, RuleOperator op)
    {
        var problems = RuleValidator.Validate(Rule(Condition(field, op, "1")));
        Assert.Contains(problems, p => p.Contains("operator is not applicable", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_UnknownField()
    {
        var problems = RuleValidator.Validate(Rule(Condition((RuleField)99, RuleOperator.Equals, "x")));
        Assert.Contains(problems, p => p.Contains("field is not supported", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_MissingHeaderName()
    {
        var problems = RuleValidator.Validate(Rule(Condition(RuleField.Header, RuleOperator.Contains, "x", headerName: " ")));
        Assert.Contains(problems, p => p.Contains("header name is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_NonNumericValue()
    {
        var problems = RuleValidator.Validate(Rule(Condition(RuleField.AgeMinutes, RuleOperator.LessThan, "ten")));
        Assert.Contains(problems, p => p.Contains("not an integer", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_DestructiveActionsWithoutAuthorization()
    {
        var problems = RuleValidator.Validate(Rule(Valid, authorized: false, actions: [Trash()]));
        Assert.Contains(problems, p => p.Contains("not authorized", StringComparison.Ordinal));

        Assert.Empty(RuleValidator.Validate(Rule(Valid, authorized: true, actions: [Trash()])));
    }

    [Fact]
    public void Validate_MoveToFolderWithoutArgument()
    {
        var problems = RuleValidator.Validate(Rule(Valid, authorized: true, actions: [Move(null)]));
        Assert.Contains(problems, p => p.Contains("no target folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_NoConditionsNoActionsAndEmptyName()
    {
        var rule = Rule(new RuleConditionGroup(), actions: [], name: " ");
        var problems = RuleValidator.Validate(rule);
        Assert.Contains(problems, p => p.Contains("no conditions", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("no actions", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("name is empty", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_ProtectCombinedWithDestructiveAndMultipleDestructive()
    {
        var problems = RuleValidator.Validate(Rule(Valid, authorized: true, actions: [Trash(), Move("x"), Protect()]));
        Assert.Contains(problems, p => p.Contains("both Protect and destructive", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("more than one destructive", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_MarkForDeletionIsValid_AndProtectCombinationIsANotice()
    {
        var mark = new RuleAction { Kind = RuleActionKind.MarkForDeletion };
        Assert.Empty(RuleValidator.Validate(Rule(Valid, actions: [mark])));

        var problems = RuleValidator.ValidateDetailed(Rule(Valid, actions: [mark, Protect()]));
        var notice = Assert.Single(problems);
        Assert.False(notice.IsError);
        Assert.Contains("Protect and MarkForDeletion", notice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DepthExceeded()
    {
        var options = new RuleEvaluatorOptions { MaxConditionDepth = 1 };
        var rule = Rule(new RuleConditionGroup { Conditions = [Valid], Groups = [Group(RuleGroupMode.All, Valid)] });
        var problems = RuleValidator.Validate(rule, options);
        Assert.Contains(problems, p => p.Contains("nested deeper", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_NullArgumentsThrow()
    {
        Assert.Throws<ArgumentNullException>(() => RuleValidator.Validate(null!));
        Assert.Throws<ArgumentNullException>(() => RuleValidator.Validate(Rule(Valid), null!));
    }

    [Fact]
    public void HasDestructiveActions()
    {
        Assert.False(RuleSafety.HasDestructiveActions(Rule(Valid, actions: [Highlight(), Protect(), new RuleAction { Kind = RuleActionKind.MarkRead }])));
        Assert.True(RuleSafety.HasDestructiveActions(Rule(Valid, actions: [Highlight(), Trash()])));
        Assert.True(RuleSafety.HasDestructiveActions(Rule(Valid, actions: [Move("x")])));
        Assert.True(RuleSafety.HasDestructiveActions(Rule(Valid, actions: [new RuleAction { Kind = RuleActionKind.ReportSpam }])));
    }

    [Fact]
    public void AsImportedSafe_ForcesSimulationAndRevokesAuthorization()
    {
        var original = Rule(Valid, order: 7, mode: RuleExecutionMode.Active, authorized: true, stopProcessing: true, actions: [Trash()]);

        var imported = RuleSafety.AsImportedSafe(original);

        Assert.Equal(RuleExecutionMode.Simulation, imported.Mode);
        Assert.False(imported.DestructiveActionsAuthorized);
        Assert.Equal(original.Id, imported.Id);
        Assert.Equal(original.Order, imported.Order);
        Assert.Equal(original.Actions, imported.Actions);
        Assert.Same(original.Conditions, imported.Conditions);
        Assert.Equal(RuleExecutionMode.Active, original.Mode);

        var result = new RuleEvaluator().Evaluate([imported], Context());
        Assert.Empty(result.EffectiveActions);
    }

    [Fact]
    public void SafetyHelpers_NullArgumentsThrow()
    {
        Assert.Throws<ArgumentNullException>(() => RuleSafety.HasDestructiveActions(null!));
        Assert.Throws<ArgumentNullException>(() => RuleSafety.AsImportedSafe(null!));
    }
}
