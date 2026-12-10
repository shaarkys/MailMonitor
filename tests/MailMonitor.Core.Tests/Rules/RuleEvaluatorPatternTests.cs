using System.Diagnostics;
using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleEvaluatorPatternTests
{
    private static RuleEvaluationContext WithSubject(string subject) => Context(Message(m => m with { Subject = subject }));

    [Theory]
    [InlineData(RuleOperator.Equals, "Quarterly Report")]
    [InlineData(RuleOperator.Contains, "QUARTERLY")]
    [InlineData(RuleOperator.StartsWith, "quarterly")]
    [InlineData(RuleOperator.EndsWith, "REPORT")]
    [InlineData(RuleOperator.Wildcard, "QUARTERLY*")]
    [InlineData(RuleOperator.Regex, "^QUARTERLY")]
    public void CaseSensitivity_IsHonouredByEveryTextOperator(RuleOperator op, string value)
    {
        Assert.True(Matches(Condition(RuleField.Subject, op, value, caseSensitive: false)));
        Assert.False(Matches(Condition(RuleField.Subject, op, value, caseSensitive: true)));
    }

    [Theory]
    [InlineData(RuleOperator.Equals, "ŽLUŤOUČKÝ KŮŇ ÚPĚL")]
    [InlineData(RuleOperator.Contains, "KŮŇ")]
    [InlineData(RuleOperator.StartsWith, "žLUŤOUČKÝ")]
    [InlineData(RuleOperator.Wildcard, "ŽLUŤ*ÚPĚL")]
    [InlineData(RuleOperator.Regex, "KŮŇ")]
    public void CzechDiacritics_MatchCaseInsensitively(RuleOperator op, string value)
    {
        var context = WithSubject("Žluťoučký kůň úpěl");
        Assert.True(Matches(Condition(RuleField.Subject, op, value), context));
        Assert.False(Matches(Condition(RuleField.Subject, op, value, caseSensitive: true), context));
    }

    [Fact]
    public void CzechDiacritics_AreNotFoldedToBaseLetters()
    {
        var context = WithSubject("Žluťoučký kůň");
        Assert.False(Matches(Condition(RuleField.Subject, RuleOperator.Contains, "kun"), context));
    }

    [Fact]
    public void DecomposedAndPrecomposedDiacritics_CompareEqual()
    {
        // "č" as c + combining caron in the message, precomposed U+010D in the rule.
        var context = WithSubject("Fakturač. 5");
        Assert.True(Matches(Condition(RuleField.Subject, RuleOperator.Contains, "fakturač"), context));
        Assert.True(Matches(Condition(RuleField.Subject, RuleOperator.Regex, "^FAKTURAČ"), context));
    }

    [Theory]
    [InlineData("price (1+1) [x].*", "price (1+1) [x].*", true)]
    [InlineData("price (1+1) [x].*", "price (11) [x].*", false)]
    [InlineData("a.b", "a.b", true)]
    [InlineData("a.b", "axb", false)]
    [InlineData("^$|\\{}", "^$|\\{}", true)]
    [InlineData("100% *", "100% off", true)]
    [InlineData("?x", "ax", true)]
    [InlineData("?x", "x", false)]
    [InlineData("**report**", "the report here", true)]
    [InlineData("report", "the report", false)]
    public void Wildcard_EscapesRegexMetacharactersAndIsAnchored(string pattern, string subject, bool expected) =>
        Assert.Equal(expected, Matches(Condition(RuleField.Subject, RuleOperator.Wildcard, pattern), WithSubject(subject)));

    [Fact]
    public void Wildcard_StarSpansLineBreaks()
    {
        var context = Context(body: "first line\nsecond line");
        Assert.True(Matches(Condition(RuleField.Body, RuleOperator.Wildcard, "first*second line"), context));
    }

    [Fact]
    public void Regex_CatastrophicBacktracking_TimesOutWithWarningInsteadOfThrowing()
    {
        var evaluator = new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.FromMilliseconds(100) });
        var context = WithSubject("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!");
        var rule = Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(a+)+$"));
        var negatedRule = Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(a+)+$", negate: true));

        var stopwatch = Stopwatch.StartNew();
        var result = evaluator.Evaluate([rule, negatedRule], context);
        stopwatch.Stop();

        Assert.Empty(result.Matches);
        Assert.Equal(2, result.Warnings.Count(w => w.Kind == RuleWarningKind.RegexTimeout));
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("aaaa", StringComparison.Ordinal));
        // Two evaluations of 100 ms each; generous bound for slow CI machines, far below exponential runtime.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Evaluation took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void Regex_TimeoutOnOneRecipientDoesNotHideMatchOnAnother()
    {
        var context = Context(Message(m => m with
        {
            To = [new("x", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!"), new("y", "aaa")],
        }));

        var (matched, warnings) = EvaluateCondition(Condition(RuleField.Recipient, RuleOperator.Regex, "^(a+)+$"), context);
        Assert.True(matched);
        Assert.Contains(warnings, w => w.Kind == RuleWarningKind.RegexTimeout);
    }

    [Theory]
    [InlineData("([unclosed")]
    [InlineData("a{2,1}")]
    [InlineData("(?<name")]
    [InlineData("\\")]
    public void Regex_InvalidPatternIsUnknownWithWarning(string pattern)
    {
        var (matched, warnings) = EvaluateCondition(Condition(RuleField.Subject, RuleOperator.Regex, pattern, negate: true));
        Assert.False(matched);
        var warning = Assert.Single(warnings);
        Assert.Equal(RuleWarningKind.InvalidPattern, warning.Kind);
    }

    [Fact]
    public void Regex_InvalidPatternWarnsOnEveryEvaluationEvenWhenCached()
    {
        var evaluator = new RuleEvaluator();
        var rule = Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(["));
        Assert.Single(evaluator.Evaluate([rule], Context()).Warnings);
        Assert.Single(evaluator.Evaluate([rule], Context()).Warnings);
    }

    [Theory]
    [InlineData(RuleOperator.Regex)]
    [InlineData(RuleOperator.Wildcard)]
    public void Pattern_LongerThanLimitIsRejectedWithWarning(RuleOperator op)
    {
        var evaluator = new RuleEvaluator(new RuleEvaluatorOptions { MaxPatternLength = 10 });
        var (matched, warnings) = EvaluateCondition(Condition(RuleField.Subject, op, "Quarterly*report", negate: true), evaluator: evaluator);
        Assert.False(matched);
        Assert.Contains(warnings, w => w.Kind == RuleWarningKind.PatternTooLong);
    }

    [Fact]
    public void Pattern_AtLimitIsAccepted()
    {
        var evaluator = new RuleEvaluator(new RuleEvaluatorOptions { MaxPatternLength = 10 });
        var (matched, warnings) = EvaluateCondition(Condition(RuleField.Subject, RuleOperator.Wildcard, "Quarterly*"), evaluator: evaluator);
        Assert.True(matched);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Regex_SamePatternDifferentCaseOptionsAreCachedSeparately()
    {
        var evaluator = new RuleEvaluator();
        var insensitive = Rule(Condition(RuleField.Subject, RuleOperator.Regex, "^quarterly"));
        var sensitive = Rule(Condition(RuleField.Subject, RuleOperator.Regex, "^quarterly", caseSensitive: true));

        Assert.Single(evaluator.Evaluate([insensitive], Context()).Matches);
        Assert.Empty(evaluator.Evaluate([sensitive], Context()).Matches);
        Assert.Single(evaluator.Evaluate([insensitive], Context()).Matches);
    }

    [Fact]
    public void Options_InvalidValuesAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleEvaluator(new RuleEvaluatorOptions { RegexTimeout = TimeSpan.FromMinutes(1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleEvaluator(new RuleEvaluatorOptions { MaxConditionDepth = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuleEvaluator(new RuleEvaluatorOptions { MaxPatternLength = 0 }));
        Assert.Throws<ArgumentNullException>(() => new RuleEvaluator(null!));
    }

    [Fact]
    public void Options_Defaults()
    {
        var options = new RuleEvaluatorOptions();
        Assert.Equal(TimeSpan.FromMilliseconds(100), options.RegexTimeout);
        Assert.Equal(8, options.MaxConditionDepth);
        Assert.Equal(1000, options.MaxPatternLength);
    }
}
