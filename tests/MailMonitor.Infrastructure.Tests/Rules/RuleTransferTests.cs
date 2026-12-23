using System.Text;
using System.Text.Json.Nodes;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.Import.PopMan;
using MailMonitor.Infrastructure.Rules;
using MailMonitor.Security.Content;
using MailMonitor.Security.Links;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests.Rules;

/// <summary>JSON rule export/import, the PopMan text converter, the body text extractor and rule settings persistence.</summary>
public sealed class RuleTransferTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly AccountSettings _home = Account("Home POP");
    private readonly AccountSettings _work = Account("Work");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Export_then_import_round_trips_safe_rules()
    {
        var service = new JsonRuleTransferService(_time);
        var rule = new MailRule
        {
            Id = Guid.NewGuid(),
            Name = "Boss",
            Order = 3,
            StopProcessing = true,
            AccountScope = [_home.Id],
            Conditions = new RuleConditionGroup
            {
                Mode = RuleGroupMode.Any,
                Conditions = [new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "Šéf" }],
            },
            Actions = [new RuleAction { Kind = RuleActionKind.Highlight, Argument = "#FF0000" }, new RuleAction { Kind = RuleActionKind.SuppressNotification }],
        };

        var exported = await ExportAsync(service, [rule]);
        var envelope = JsonNode.Parse(exported)!;
        Assert.Equal(JsonRuleTransferService.FormatMarker, envelope["format"]!.GetValue<string>());
        Assert.Equal(1, envelope["version"]!.GetValue<int>());
        Assert.Equal("Highlight", envelope["rules"]![0]!["actions"]![0]!["kind"]!.GetValue<string>());

        var result = await ImportAsync(service, exported, []);

        Assert.False(result.Rejected);
        Assert.Empty(result.Notices);
        var imported = Assert.Single(result.Rules);
        Assert.Equal(RuleFingerprint.ComputeRule(rule), RuleFingerprint.ComputeRule(imported));
        Assert.Equal(rule.Id, imported.Id);
        Assert.Equal(rule.Order, imported.Order);
        Assert.True(imported.StopProcessing);
    }

    [Fact]
    public async Task Imported_server_actions_are_forced_to_simulation_without_authorization()
    {
        var service = new JsonRuleTransferService(_time);
        var destructive = new MailRule
        {
            Id = Guid.NewGuid(),
            Name = "Spam",
            Mode = RuleExecutionMode.Active,
            DestructiveActionsAuthorized = true,
            Conditions = new RuleConditionGroup { Conditions = [new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "win" }] },
            Actions = [new RuleAction { Kind = RuleActionKind.MoveToTrash }],
        };
        var flag = destructive with { Id = Guid.NewGuid(), Name = "Flag", DestructiveActionsAuthorized = false, Actions = [new RuleAction { Kind = RuleActionKind.Flag }] };

        var result = await ImportAsync(service, await ExportAsync(service, [destructive, flag]), []);

        Assert.All(result.Rules, r =>
        {
            Assert.Equal(RuleExecutionMode.Simulation, r.Mode);
            Assert.False(r.DestructiveActionsAuthorized);
        });
        Assert.Equal(2, result.Notices.Count(n => n.Code == RuleTransferNoticeCodes.RuleSetToSimulation));
    }

    [Fact]
    public async Task Conflicting_ids_are_replaced_and_unknown_scopes_never_widen_a_rule()
    {
        var service = new JsonRuleTransferService(_time);
        var existing = Guid.NewGuid();
        var unknown = AccountId.New();
        var json = $$"""
            { "format": "rules-export", "version": 1, "rules": [
              { "id": "{{existing}}", "name": "A", "conditions": { "conditions": [ { "field": "Subject", "operator": "Contains", "value": "x" } ] }, "actions": [ { "kind": "Highlight", "argument": "#00FF00" } ] },
              { "id": "{{existing}}", "name": "B", "accountScope": [ "{{_home.Id}}", "{{unknown}}" ] },
              { "name": "C", "accountScope": [ "{{unknown}}" ] },
              { "id": "00000000-0000-0000-0000-000000000000", "name": "  " }
            ] }
            """;

        var result = await ImportAsync(service, json, [existing]);

        Assert.Equal(4, result.Rules.Count);
        Assert.Equal(4, result.Rules.Select(r => r.Id).Distinct().Count());
        Assert.DoesNotContain(result.Rules, r => r.Id == existing || r.Id == Guid.Empty);
        Assert.True(result.Rules[0].IsEnabled);
        Assert.Equal([_home.Id], result.Rules[1].AccountScope);
        Assert.Contains(result.Notices, n => n.Code == RuleTransferNoticeCodes.AccountScopeRemoved && n.RuleName == "B");
        Assert.False(result.Rules[2].IsEnabled);
        Assert.Equal([unknown], result.Rules[2].AccountScope);
        Assert.Contains(result.Notices, n => n.Code == RuleTransferNoticeCodes.RuleDisabledNoAccount && n.RuleName == "C");
        Assert.Equal("Imported rule", result.Rules[3].Name);
        Assert.Equal(4, result.Notices.Count(n => n.Code == RuleTransferNoticeCodes.RuleIdReplaced));
    }

    [Fact]
    public async Task Invalid_rules_are_disabled_or_skipped_but_never_abort_the_import()
    {
        var service = new JsonRuleTransferService(_time);
        var json = """
            { "format": "rules-export", "version": 1, "rules": [
              { "name": "Regex", "conditions": { "conditions": [ { "field": "Subject", "operator": "Regex", "value": "(" } ] } },
              { "name": "BadEnum", "mode": 1 },
              42,
              { "name": "Color", "actions": [ { "kind": "Highlight", "argument": "red" } ] }
            ] }
            """;

        var result = await ImportAsync(service, json, []);

        Assert.Equal(["Regex", "Color"], result.Rules.Select(r => r.Name));
        Assert.All(result.Rules, r => Assert.False(r.IsEnabled));
        Assert.Equal(2, result.Notices.Count(n => n.Code == RuleTransferNoticeCodes.RuleUnreadable));
        Assert.Contains(result.Notices, n => n.Code == RuleTransferNoticeCodes.RuleUnreadable && n.RuleName == "BadEnum");
        Assert.Contains(result.Notices, n => n.Code == RuleTransferNoticeCodes.RuleInvalid && n.RuleName == "Regex");
        Assert.Contains(result.Notices, n => n.Code == RuleTransferNoticeCodes.RuleInvalid && n.RuleName == "Color");
    }

    [Theory]
    [InlineData("not json", RuleTransferNoticeCodes.InvalidFormat)]
    [InlineData("""{ "format": "rules-export", "version": 1, "rules": [] } // comment""", RuleTransferNoticeCodes.InvalidFormat)]
    [InlineData("""{ "format": "other", "version": 1, "rules": [] }""", RuleTransferNoticeCodes.InvalidFormat)]
    [InlineData("""{ "format": "rules-export", "rules": [] }""", RuleTransferNoticeCodes.InvalidFormat)]
    [InlineData("""{ "format": "rules-export", "version": 1, "rules": {} }""", RuleTransferNoticeCodes.InvalidFormat)]
    [InlineData("""{ "format": "rules-export", "version": 2, "rules": [] }""", RuleTransferNoticeCodes.UnsupportedVersion)]
    [InlineData("""[ { "name": "x" } ]""", RuleTransferNoticeCodes.InvalidFormat)]
    public async Task Malformed_files_are_rejected(string json, string code)
    {
        var result = await ImportAsync(new JsonRuleTransferService(_time), json, []);

        Assert.True(result.Rejected);
        Assert.Equal(code, Assert.Single(result.Notices).Code);
    }

    [Fact]
    public async Task Oversized_and_deeply_nested_files_are_rejected()
    {
        var service = new JsonRuleTransferService(_time);
        var big = new string(' ', JsonRuleTransferService.MaxImportBytes + 1);
        Assert.Equal(RuleTransferNoticeCodes.TooLarge, Assert.Single((await ImportAsync(service, big, [])).Notices).Code);

        var deep = """{ "format": "rules-export", "version": 1, "rules": [""" + string.Concat(Enumerable.Repeat("[", 100)) + string.Concat(Enumerable.Repeat("]", 100)) + "] }";
        Assert.Equal(RuleTransferNoticeCodes.InvalidFormat, Assert.Single((await ImportAsync(service, deep, [])).Notices).Code);

        var many = """{ "format": "rules-export", "version": 1, "rules": [""" + string.Join(",", Enumerable.Repeat("{}", JsonRuleTransferService.MaxRules + 1)) + "] }";
        Assert.Equal(RuleTransferNoticeCodes.TooLarge, Assert.Single((await ImportAsync(service, many, [])).Notices).Code);
    }

    [Fact]
    public void PopMan_text_converts_with_safe_defaults()
    {
        var converter = new PopManRuleTextConverter();
        var text = """
            define list Spam = { "viagra", 'casino' }

            [Name="Boss", Account="home pop"]
            From contains "boss@example.com" -> Color(#FF8800), NotNew

            [Name="Junk"]
            Subject or Message contains any of $Spam -> MarkForDelete

            [Name="Run"]
            Subject contains "x" -> Open("calc.exe")
            """;

        var result = converter.ConvertPopManRules(text, [_home, _work]);

        Assert.DoesNotContain(result.Notices, n => n.Severity == ImportNoticeSeverity.Error);
        var boss = result.Rules.Single(d => d.Rule.Name == "Boss").Rule;
        Assert.Equal([_home.Id], boss.AccountScope);
        Assert.Equal([RuleActionKind.Highlight, RuleActionKind.SuppressNotification], boss.Actions.Select(a => a.Kind));
        Assert.Equal("#FF8800", boss.Actions[0].Argument, ignoreCase: true);

        var junk = result.Rules.Single(d => d.Rule.Name == "Junk").Rule;
        // PopMan's MarkForDelete only marks the message; nothing is moved or deleted on the server.
        Assert.Equal(RuleActionKind.MarkForDeletion, Assert.Single(junk.Actions).Kind);
        Assert.True(RuleRequirements.NeedsBody(junk));
        Assert.All(result.Rules, d =>
        {
            Assert.Equal(RuleExecutionMode.Simulation, d.Rule.Mode);
            Assert.False(d.Rule.DestructiveActionsAuthorized);
        });
        Assert.DoesNotContain(result.Rules, d => d.Rule.Actions.Any(a => a.Argument?.Contains("calc", StringComparison.Ordinal) == true));
        Assert.NotEmpty(result.Unsupported);
    }

    [Fact]
    public void PopMan_text_over_the_size_limit_is_refused()
    {
        var result = new PopManRuleTextConverter().ConvertPopManRules(new string('x', PopManRuleTextConverter.MaxTextLength + 1), []);

        Assert.Empty(result.Rules);
        Assert.Equal(ImportNoticeCodes.SourceFileTooLarge, Assert.Single(result.Notices).Code);
    }

    [Fact]
    public async Task Body_extractor_returns_bounded_plain_text()
    {
        var extractor = new SafeReaderBodyTextExtractor(new SafeMessageReader(new LinkInspector(), _time));

        var plain = await ExtractAsync(extractor, "text/plain; charset=utf-8", "Hello casino world " + new string('a', 5000), 100);
        Assert.NotNull(plain);
        Assert.StartsWith("Hello casino world", plain, StringComparison.Ordinal);
        Assert.True(plain.Length <= 100);

        var html = await ExtractAsync(extractor, "text/html; charset=utf-8", "<html><body><p>Win <b>now</b></p><script>alert(1)</script></body></html>", 1000);
        Assert.NotNull(html);
        Assert.Contains("Win", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_without_rule_execution_load_defaults_and_custom_values_round_trip()
    {
        var path = _temp.Combine("config", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{ "schemaVersion": 1, "rules": [ { "id": "6f1d7a33-46b0-4c1e-9a55-1d0e3a6d2b10", "name": "Old" } ] }""", Ct);

        using (var store = new JsonConfigurationStore(path, _time, new ListLogger<JsonConfigurationStore>()))
        {
            var loaded = await store.LoadAsync(Ct);
            Assert.True(loaded.RuleExecution.AllowBodyFetchForRules);
            Assert.Equal(new RuleExecutionSettings().MaxBodyFetchesPerCycle, loaded.RuleExecution.MaxBodyFetchesPerCycle);
            Assert.True(Assert.Single(loaded.Rules).IsEnabled);

            await store.SaveAsync(loaded with { RuleExecution = new RuleExecutionSettings { AllowBodyFetchForRules = false, MaxBodyFetchesPerCycle = 7 } }, Ct);
        }

        Assert.Contains("\"ruleExecution\"", await File.ReadAllTextAsync(path, Ct), StringComparison.Ordinal);
        using var reloaded = new JsonConfigurationStore(path, _time, new ListLogger<JsonConfigurationStore>());
        var again = await reloaded.LoadAsync(Ct);
        Assert.False(again.RuleExecution.AllowBodyFetchForRules);
        Assert.Equal(7, again.RuleExecution.MaxBodyFetchesPerCycle);
    }

    [Fact]
    public async Task Partial_rule_execution_object_keeps_defaults_for_omitted_members()
    {
        var path = _temp.Combine("config", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{ "schemaVersion": 1, "ruleExecution": { "maxBodyFetchesPerCycle": 3 } }""", Ct);

        using var store = new JsonConfigurationStore(path, _time, new ListLogger<JsonConfigurationStore>());
        var loaded = await store.LoadAsync(Ct);

        Assert.Equal(3, loaded.RuleExecution.MaxBodyFetchesPerCycle);
        Assert.True(loaded.RuleExecution.AllowBodyFetchForRules);
        Assert.Equal(new RuleExecutionSettings().MaxBodyFetchBytes, loaded.RuleExecution.MaxBodyFetchBytes);
    }

    private static async Task<string?> ExtractAsync(SafeReaderBodyTextExtractor extractor, string contentType, string body, int maxChars)
    {
        var mime = $"From: a@example.com\r\nTo: b@example.org\r\nSubject: t\r\nMIME-Version: 1.0\r\nContent-Type: {contentType}\r\n\r\n{body}\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(mime));
        return await extractor.ExtractPlainTextAsync(stream, maxChars, Ct);
    }

    private static async Task<string> ExportAsync(JsonRuleTransferService service, IReadOnlyList<MailRule> rules)
    {
        using var stream = new MemoryStream();
        await service.ExportAsync(rules, stream, Ct);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task<RuleImportResult> ImportAsync(JsonRuleTransferService service, string json, IReadOnlyCollection<Guid> existing)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await service.ImportAsync(stream, existing, [_home, _work], Ct);
    }

    private static AccountSettings Account(string name) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Pop3,
    };
}
