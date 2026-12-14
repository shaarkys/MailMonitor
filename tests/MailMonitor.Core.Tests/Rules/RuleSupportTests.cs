using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;
using Xunit;
using static MailMonitor.Core.Tests.Rules.RuleTestData;

namespace MailMonitor.Core.Tests.Rules;

public sealed class RuleSupportTests
{
    [Fact]
    public void RuleHash_IgnoresNameOrderAndEnabledState_ButNotBehaviour()
    {
        var rule = Rule(SubjectContains("a"), actions: [Highlight()]);
        var hash = RuleFingerprint.ComputeRule(rule);

        Assert.Equal(hash, RuleFingerprint.ComputeRule(rule with { Name = "renamed", Order = 9, IsEnabled = false, StopProcessing = true }));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRule(rule with { Mode = RuleExecutionMode.Simulation }));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRule(rule with { DestructiveActionsAuthorized = true }));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRule(rule with { AccountScope = [Account] }));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRule(rule with { Actions = [Highlight("#000000")] }));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRule(Rule(SubjectContains("b"), actions: [Highlight()], id: rule.Id)));
        Assert.Equal(64, hash.Length);
    }

    [Fact]
    public void RuleHash_EncodingIsUnambiguous()
    {
        var first = Rule(Group(RuleGroupMode.All, SubjectContains("ab"), SubjectContains("c")));
        var second = Rule(Group(RuleGroupMode.All, SubjectContains("a"), SubjectContains("bc")), id: first.Id);

        Assert.NotEqual(RuleFingerprint.ComputeRule(first with { Actions = second.Actions }), RuleFingerprint.ComputeRule(second));
    }

    [Fact]
    public void RuleSetHash_ChangesWithOrderNamesAndEnabledState_AndIsIndependentOfListOrder()
    {
        var a = Rule(SubjectContains("a"), order: 1, name: "A");
        var b = Rule(SubjectContains("b"), order: 2, name: "B");
        var hash = RuleFingerprint.ComputeRuleSet([a, b]);

        Assert.Equal(hash, RuleFingerprint.ComputeRuleSet([b, a]));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRuleSet([a with { Name = "A2" }, b]));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRuleSet([a with { Order = 3 }, b]));
        Assert.NotEqual(hash, RuleFingerprint.ComputeRuleSet([a with { IsEnabled = false }, b]));
        Assert.Equal(RuleFingerprint.ComputeRuleSet([]), RuleFingerprint.ComputeRuleSet([]));
    }

    [Fact]
    public void NeedsBody_FindsNestedBodyConditions()
    {
        var nested = Rule(new RuleConditionGroup
        {
            Conditions = [SubjectContains("a")],
            Groups = [new RuleConditionGroup { Conditions = [Condition(RuleField.Body, RuleOperator.Contains, "x")] }],
        });

        Assert.True(RuleRequirements.NeedsBody(nested));
        Assert.False(RuleRequirements.NeedsBody(Rule(SubjectContains("a"))));
    }

    [Fact]
    public void ApplicableRules_FiltersDisabledScopedAndUnassigned_InOrder()
    {
        var account = new AccountSettings { Id = Account, DisplayName = "A", Protocol = MailProtocol.Mock };
        var late = Rule(SubjectContains("a"), order: 5, name: "late");
        var early = Rule(SubjectContains("a"), order: 1, name: "early");
        var disabled = Rule(SubjectContains("a"), name: "disabled") with { IsEnabled = false };
        var foreign = Rule(SubjectContains("a"), name: "foreign") with { AccountScope = [OtherAccount] };
        var scoped = Rule(SubjectContains("a"), order: 3, name: "scoped") with { AccountScope = [Account] };

        Assert.Equal(["early", "scoped", "late"], RuleRequirements.ApplicableRules([late, early, disabled, foreign, scoped], account).Select(r => r.Name));
        Assert.Equal(["late"], RuleRequirements.ApplicableRules([late, early, scoped], account with { RuleIds = [late.Id] }).Select(r => r.Name));
    }

    [Fact]
    public void ValidateDetailed_SeparatesErrorsFromSafetyNotices()
    {
        var problems = RuleValidator.ValidateDetailed(Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(["), actions: [Trash(), Protect()]));

        Assert.Contains(problems, p => p.IsError && p.Message.Contains("regular expression", StringComparison.Ordinal));
        Assert.Contains(problems, p => !p.IsError && p.Message.Contains("not authorized", StringComparison.Ordinal));
        Assert.Contains(problems, p => !p.IsError && p.Message.Contains("Protect", StringComparison.Ordinal));
        Assert.Equal(problems.Select(p => p.Message), RuleValidator.Validate(Rule(Condition(RuleField.Subject, RuleOperator.Regex, "(["), actions: [Trash(), Protect()])));
    }

    [Fact]
    public void ExecutionSettings_AreClampedWhenUsed()
    {
        var settings = new RuleExecutionSettings { MaxBodyFetchBytes = 1, MaxBodyTextChars = int.MaxValue, MaxBodyFetchesPerCycle = -5 };

        Assert.Equal(RuleExecutionSettings.MinBodyFetchBytes, settings.EffectiveMaxBodyFetchBytes);
        Assert.Equal(RuleExecutionSettings.MaxBodyTextCharsLimit, settings.EffectiveMaxBodyTextChars);
        Assert.Equal(0, settings.EffectiveMaxBodyFetchesPerCycle);
        Assert.True(new RuleExecutionSettings().AllowBodyFetchForRules);
    }

    [Fact]
    public void BodyCache_IsBoundedByCountAndSize_AndEvictsLeastRecentlyUsed()
    {
        var cache = new RuleBodyCache(maxEntries: 2, maxTotalChars: 10);
        var k1 = new MessageKey(Account, "1");
        var k2 = new MessageKey(Account, "2");
        var k3 = new MessageKey(Account, "3");

        cache.Add(k1, "aaa");
        cache.Add(k2, "bbb");
        Assert.Equal("aaa", cache.TryGet(k1));
        cache.Add(k3, "ccc");

        Assert.Null(cache.TryGet(k2));
        Assert.Equal("aaa", cache.TryGet(k1));
        cache.Add(k2, "0123456789");
        Assert.Equal(1, cache.Count);
        cache.Add(k3, new string('x', 11));
        Assert.Null(cache.TryGet(k3));
    }
}
