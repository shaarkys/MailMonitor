using System.Text.RegularExpressions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Infrastructure.Import.PopMan;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>Rules.txt grammar and mapping (popman.md §6.2–§6.3) with synthetic rule files.</summary>
public sealed class PopManRulesTests
{
    private static readonly AccountId HomeId = AccountId.New();

    private static (List<ImportedRuleDraft> Drafts, List<ImportUnsupportedItem> Unsupported, List<ImportNotice> Notices) Map(string rulesText)
    {
        var drafts = new List<ImportedRuleDraft>();
        var unsupported = new List<ImportUnsupportedItem>();
        var notices = new List<ImportNotice>();
        var accounts = new Dictionary<string, AccountId>(StringComparer.OrdinalIgnoreCase) { ["Home POP"] = HomeId };
        PopManRuleMapper.MapRules(PopManRulesParser.Parse(rulesText), accounts, drafts, unsupported, notices);
        return (drafts, unsupported, notices);
    }

    [Fact]
    public void Or_binds_more_strongly_than_and()
    {
        var (drafts, unsupported, _) = Map("""Subject contains "a" or Subject contains "b" and From contains "c" or To contains "d" -> NotNew""");

        Assert.Empty(unsupported);
        var root = Assert.Single(drafts).Rule.Conditions;
        Assert.Equal(RuleGroupMode.All, root.Mode);
        Assert.Empty(root.Conditions);
        Assert.Equal(2, root.Groups.Count);

        var first = root.Groups[0];
        Assert.Equal(RuleGroupMode.Any, first.Mode);
        Assert.Equal(["a", "b"], first.Conditions.Select(c => c.Value));

        var second = root.Groups[1];
        Assert.Equal(RuleGroupMode.Any, second.Mode);

        // From expands to address OR display name, flattened into the OR group, plus the recipient condition.
        Assert.Equal(
            [RuleField.SenderAddress, RuleField.SenderDisplayName, RuleField.Recipient],
            second.Conditions.Select(c => c.Field));
    }

    [Fact]
    public void Quoting_escapes_comments_and_forward_references_are_supported()
    {
        var (drafts, unsupported, notices) = Map("""
            # A comment line
            [Name="Rumor ~"mill~"", Account={"Home POP"}]
            Subject contains any of $Words  # trailing comment
              -> Color(#00ff80), PrependSubject("[x]")

            define list Words = { "free", 'Ru~'mor', regex:"^win+er$" }
            """);

        Assert.Empty(unsupported);
        Assert.DoesNotContain(notices, n => n.Code == ImportNoticeCodes.RuleFileWouldBeRejectedByPopMan);
        var draft = Assert.Single(drafts);
        Assert.Equal("Rumor \"mill\"", draft.Rule.Name);
        Assert.Equal([HomeId], draft.Rule.AccountScope);
        Assert.Equal(2, draft.Line);
        Assert.Equal("rule@2", draft.ItemId);

        var group = draft.Rule.Conditions;
        Assert.Equal(RuleGroupMode.Any, group.Mode);
        Assert.Equal(3, group.Conditions.Count);
        Assert.Equal(RuleOperator.Contains, group.Conditions[0].Operator);
        Assert.Equal("free", group.Conditions[0].Value);

        var word = group.Conditions[1];
        Assert.Equal(RuleOperator.Regex, word.Operator);
        Assert.False(word.CaseSensitive);
        var wordRegex = new Regex(word.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        Assert.Matches(wordRegex, "a ru'mor here");
        Assert.Matches(wordRegex, "(Ru'mor)");
        Assert.DoesNotMatch(wordRegex, "xRu'mors");

        var regex = group.Conditions[2];
        Assert.Equal(RuleOperator.Regex, regex.Operator);
        Assert.True(regex.CaseSensitive);
        Assert.Equal("^win+er$", regex.Value);
        Assert.Contains(draft.Notices, n => n.Code == ImportNoticeCodes.RuleRegexVerify);

        Assert.Equal(
            [new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#00FF80" }, new RuleAction { Kind = RuleActionKind.AssignCategory, Argument = "[x]" }],
            draft.Rule.Actions);
        Assert.Contains(draft.Notices, n => n.Code == ImportNoticeCodes.RulePrependSubjectAsCategory);
    }

    [Fact]
    public void Destructive_actions_are_imported_as_move_to_trash_in_simulation()
    {
        var (drafts, _, _) = Map("""
            Subject contains "spam" -> Delete

            From equals "x@example.com" -> MarkForDelete, Delete
            """);

        Assert.Equal(2, drafts.Count);
        foreach (var draft in drafts)
        {
            Assert.Equal(RuleActionKind.MoveToTrash, Assert.Single(draft.Rule.Actions).Kind);
            Assert.Equal(RuleExecutionMode.Simulation, draft.Rule.Mode);
            Assert.False(draft.Rule.DestructiveActionsAuthorized);
            Assert.True(draft.Rule.IsEnabled);
        }

        Assert.Contains(drafts[0].Notices, n => n.Code == ImportNoticeCodes.RuleDeleteWasImmediate);
        Assert.Equal("Rule #1", drafts[0].Rule.Name);
        Assert.Equal("Rule #2", drafts[1].Rule.Name);
    }

    [Fact]
    public void Mark_for_delete_alone_is_imported_as_a_local_mark()
    {
        var (drafts, _, _) = Map("""From equals "x@example.com" -> MarkForDelete, NotNew""");

        var draft = Assert.Single(drafts);
        Assert.Equal([RuleActionKind.MarkForDeletion, RuleActionKind.SuppressNotification], draft.Rule.Actions.Select(a => a.Kind));
        Assert.All(draft.Rule.Actions, a => Assert.False(a.IsDestructive));
        Assert.DoesNotContain(draft.Notices, n => n.Code == ImportNoticeCodes.RuleDeleteWasImmediate);
        Assert.Equal(RuleExecutionMode.Simulation, draft.Rule.Mode);
    }

    [Theory]
    [InlineData(true, RuleActionKind.MarkForDeletion)]
    [InlineData(false, RuleActionKind.MoveToTrash)]
    public void The_black_list_marks_only_when_PopMan_only_marked(bool marksOnly, RuleActionKind expected)
    {
        var draft = PopManRuleMapper.MapBlackList([new PopManListEntry("spam@example.com", IsAddress: true)], marksOnly);

        Assert.NotNull(draft);
        Assert.Equal(expected, Assert.Single(draft.Rule.Actions).Kind);
        Assert.False(draft.Rule.DestructiveActionsAuthorized);
        Assert.Equal(RuleExecutionMode.Simulation, draft.Rule.Mode);
    }

    [Fact]
    public void Open_and_print_actions_disable_the_rule_and_are_dropped()
    {
        var (drafts, _, _) = Map("""Subject contains "invoice" -> Open("C:\Windows\System32\calc.exe", "-x"), NotNew, Print""");

        var draft = Assert.Single(drafts);
        Assert.False(draft.Rule.IsEnabled);
        Assert.Equal([RuleActionKind.SuppressNotification], draft.Rule.Actions.Select(a => a.Kind));
        Assert.Equal(2, draft.Notices.Count(n => n.Code == ImportNoticeCodes.RuleActionUnsupported));
        Assert.DoesNotContain("calc", draft.Rule.Actions.Select(a => a.Argument ?? string.Empty), StringComparer.Ordinal);
    }

    [Fact]
    public void Rule_with_only_unsupported_actions_is_reported_not_imported()
    {
        var (drafts, unsupported, _) = Map("""Subject contains "x" -> Print""");

        Assert.Empty(drafts);
        Assert.Equal(ImportNoticeCodes.RuleNoSupportedActions, Assert.Single(unsupported).Reason.Code);
    }

    [Fact]
    public void Syntax_errors_are_isolated_per_item_with_line_numbers()
    {
        var (drafts, unsupported, notices) = Map("""
            Subject contains "ok" -> NotNew

            Subject frobnicates "bad" -> NotNew

            Subject contains "unterminated -> NotNew

            Subject contains "ok2" -> Read
            """);

        Assert.Equal(2, drafts.Count);
        Assert.Equal(2, unsupported.Count);
        Assert.Equal([3, 5], unsupported.Select(u => u.Reason.Line));
        Assert.All(unsupported, u => Assert.Equal(ImportNoticeCodes.RuleSyntaxError, u.Reason.Code));
        Assert.Contains(notices, n => n.Code == ImportNoticeCodes.RuleFileWouldBeRejectedByPopMan);
        Assert.Contains(drafts[1].Notices, n => n.Code == ImportNoticeCodes.RuleMarkReadChangesServer);
    }

    [Fact]
    public void Undefined_reference_and_unknown_action_make_the_rule_unsupported()
    {
        var (drafts, unsupported, notices) = Map("""
            Subject contains any of Missing -> NotNew

            Subject contains "x" -> Explode
            """);

        Assert.Empty(drafts);
        Assert.Contains(unsupported, u => u.Reason.Code == ImportNoticeCodes.RuleUndefinedReference && u.Reason.Argument == "Missing");
        Assert.Contains(unsupported, u => u.Reason.Code == ImportNoticeCodes.RuleSyntaxError);
        Assert.Contains(notices, n => n.Code == ImportNoticeCodes.RuleFileWouldBeRejectedByPopMan);
    }

    [Theory]
    [InlineData("Header contains \"x\" -> NotNew")]
    [InlineData("Mail contains \"x\" -> NotNew")]
    [InlineData("HTML contains \"x\" -> NotNew")]
    [InlineData("<X-Raw> contains \"x\" -> NotNew")]
    [InlineData("Subject+From contains all of {\"a\", \"b\"} -> NotNew")]
    [InlineData("Subject contains regex:\"(unclosed\" -> NotNew")]
    public void Conditions_without_equivalent_make_the_rule_unsupported(string rule)
    {
        var (drafts, unsupported, _) = Map(rule);

        Assert.Empty(drafts);
        Assert.Single(unsupported);
    }

    [Fact]
    public void Quantors_negation_and_area_joins_map_to_groups()
    {
        var (drafts, unsupported, _) = Map("""
            Subject not contains none of {"a","b"} and X-Spam-Flag equals "YES" and Message+Subject contains none of {"c"} and Subject is empty and Subject and From not begins with "z" -> NotNew
            """);

        Assert.Empty(unsupported);
        var root = Assert.Single(drafts).Rule.Conditions;
        Assert.Equal(RuleGroupMode.All, root.Mode);

        // "not none of" == "any of"
        var anyOf = root.Groups.First(g => g.Conditions.Any(c => c.Value == "a"));
        Assert.Equal(RuleGroupMode.Any, anyOf.Mode);
        Assert.False(anyOf.Negate);

        Assert.Contains(root.Conditions, c => c is { Field: RuleField.Header, HeaderName: "X-Spam-Flag", Operator: RuleOperator.Equals, Value: "YES" });
        Assert.Contains(root.Conditions, c => c is { Field: RuleField.Subject, Operator: RuleOperator.Equals, Value: "" });
        Assert.Contains(drafts[0].Notices, n => n.Code == ImportNoticeCodes.RuleRequiresBody);

        // "Subject and From not begins with z": negated AND over (subject, from-address OR from-name).
        Assert.Contains(root.Groups, g => g.Negate && g.Mode == RuleGroupMode.All);
        Assert.DoesNotContain(RuleValidator.Validate(drafts[0].Rule), p => !p.Contains("destructive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Unmatched_account_names_disable_the_rule()
    {
        var (drafts, _, _) = Map("""[Account="Nope"] Subject contains "x" -> NotNew""");

        var draft = Assert.Single(drafts);
        Assert.False(draft.Rule.IsEnabled);
        Assert.Contains(draft.Notices, n => n.Code == ImportNoticeCodes.RuleAccountUnmatched && n.Argument == "Nope");
    }

    [Theory]
    [InlineData("Color(zz0000)")]
    [InlineData("Color(12345)")]
    [InlineData("Color()")]
    public void Invalid_colors_disable_the_rule(string action)
    {
        var (drafts, _, _) = Map("Subject contains \"x\" -> NotNew, " + action);

        var draft = Assert.Single(drafts);
        Assert.False(draft.Rule.IsEnabled);
        Assert.Contains(draft.Notices, n => n.Code == ImportNoticeCodes.RuleColorInvalid);
    }

    [Fact]
    public void Same_rule_text_has_the_same_content_hash()
    {
        var first = Map("Subject contains \"x\"   ->   NotNew").Drafts.Single();
        var second = Map("Subject contains \"x\" -> NotNew").Drafts.Single();
        var other = Map("Subject contains \"y\" -> NotNew").Drafts.Single();

        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.NotEqual(first.ContentHash, other.ContentHash);
    }

    [Fact]
    public void Oversized_items_and_token_floods_are_bounded()
    {
        var huge = "Subject contains any of {" + string.Join(",", Enumerable.Range(0, 30_000).Select(i => "\"" + i + "\"")) + "} -> NotNew";
        var (drafts, unsupported, _) = Map(huge);

        Assert.Empty(drafts);
        Assert.Contains(unsupported, u => u.Reason.Code == ImportNoticeCodes.RuleTooLarge);
    }
}
