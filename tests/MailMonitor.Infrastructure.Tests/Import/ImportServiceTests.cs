using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Security;
using MailMonitor.Infrastructure.Configuration;
using MailMonitor.Infrastructure.Import;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>Preview, duplicate detection, idempotent apply, integrity and the configuration target.</summary>
public sealed class ImportServiceTests : IDisposable
{
    private static readonly string IniPath = PopManImportSourceTests.IniPath;
    private static readonly string DataFolder = PopManImportSourceTests.DataFolder;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static ImportHarness PopManHarness()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, PopManImportSourceTests.BasicIni, Fixtures.Windows1252);
        harness.Files.AddText(Path.Combine(DataFolder, "Rules.txt"), Fixtures.Crlf("""
            [Name="Home quiet", Account="Home POP"]
            Subject contains "newsletter" -> NotNew

            [Account="Work POP TLS"]
            Subject contains "invoice" -> Color(00FF00)

            Subject contains "lottery" -> Delete
            """));
        harness.Files.AddText(Path.Combine(DataFolder, "BlackList.dat"), "spam@example.com\r\n");
        return harness;
    }

    [Fact]
    public async Task Apply_commits_selected_items_once_and_reapply_does_not_duplicate()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;

        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        Assert.All(plan.Accounts, a => Assert.NotEqual(ImportItemStatus.Duplicate, a.Status));
        Assert.Equal(harness.Time.GetUtcNow(), plan.CreatedUtc);

        var result = await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        Assert.Equal(3, result.ImportedAccountCount);
        Assert.Equal(4, result.ImportedRuleCount);
        Assert.True(result.GeneralSettingsApplied);
        Assert.Equal(1, harness.Store.SaveCount);

        var config = harness.Store.Current;
        Assert.Equal(3, config.Accounts.Count);
        Assert.Equal([0, 1, 2], config.Accounts.Select(a => a.SortOrder));
        Assert.All(config.Accounts, a => Assert.Null(a.Authentication.PasswordReference));
        Assert.Equal(4, config.Rules.Count);
        Assert.All(config.Rules, r =>
        {
            Assert.Equal(RuleExecutionMode.Simulation, r.Mode);
            Assert.False(r.DestructiveActionsAuthorized);
        });
        Assert.Equal("cs", config.General.Language);

        // Rules bound to the imported accounts by PopMan account name.
        var home = config.Accounts.Single(a => a.DisplayName == "Home POP");
        Assert.Equal([home.Id], config.Rules.Single(r => r.Name == "Home quiet").AccountScope);
        Assert.Equal(7, harness.Ledger.Entries.Count);

        // Same plan again: everything is recognized and skipped.
        var again = await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);
        Assert.Equal(0, again.ImportedAccountCount);
        Assert.Equal(0, again.ImportedRuleCount);
        Assert.All(again.Accounts, a => Assert.Equal(ImportItemOutcome.SkippedDuplicate, a.Outcome));
        Assert.All(again.Rules, r => Assert.Equal(ImportItemOutcome.SkippedDuplicate, r.Outcome));
        Assert.Equal(3, harness.Store.Current.Accounts.Count);
        Assert.Equal(4, harness.Store.Current.Rules.Count);

        // A fresh preview marks everything as duplicate and selects nothing by default.
        var replan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        Assert.All(replan.Accounts, a => Assert.Equal(ImportItemStatus.Duplicate, a.Status));
        Assert.All(replan.Rules, r => Assert.Equal(ImportItemStatus.Duplicate, r.Status));
        Assert.Empty(ImportSelection.Defaults(replan).AccountItemIds);
    }

    [Fact]
    public async Task Existing_accounts_are_detected_by_protocol_host_and_login()
    {
        var harness = PopManHarness();
        var existing = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Mine",
            Protocol = MailProtocol.Pop3,
            UserName = "ALICE@example.com",
            Server = new ServerEndpoint("POP.EXAMPLE.COM.", 995, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
        };
        harness.Store.Current = new AppConfiguration { Accounts = [existing] };
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;

        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        var duplicate = plan.Accounts.Single(a => a.ItemId == "Acc1");
        Assert.Equal(ImportItemStatus.Duplicate, duplicate.Status);
        Assert.Equal(existing.Id, duplicate.DuplicateOf);
        Assert.False(duplicate.IsSelectedByDefault);

        // Selected anyway with the default (skip): the rule scoped to it binds to the existing account.
        var selection = ImportSelection.Defaults(plan) with
        {
            AccountItemIds = plan.Accounts.Select(a => a.ItemId).ToHashSet(StringComparer.Ordinal),
        };
        var result = await service.ApplyAsync(plan, selection, ct);

        Assert.Equal(ImportItemOutcome.SkippedDuplicate, result.Accounts.Single(a => a.ItemId == "Acc1").Outcome);
        var config = harness.Store.Current;
        Assert.Equal(3, config.Accounts.Count);
        Assert.Equal(existing, config.Accounts[0]);
        Assert.Equal([existing.Id], config.Rules.Single(r => r.Name == "Home quiet").AccountScope);
    }

    [Fact]
    public async Task Duplicate_can_be_added_as_new_on_explicit_request()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        var replan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        var selection = new ImportSelection
        {
            AccountItemIds = new HashSet<string>(StringComparer.Ordinal) { "Acc2" },
            DuplicateActions = new Dictionary<string, ImportDuplicateAction>(StringComparer.Ordinal) { ["Acc2"] = ImportDuplicateAction.AddAsNew },
        };
        var result = await service.ApplyAsync(replan, selection, ct);

        Assert.Equal(1, result.ImportedAccountCount);
        Assert.Equal(4, harness.Store.Current.Accounts.Count);
        Assert.Equal(4, harness.Store.Current.Accounts.Select(a => a.Id).Distinct().Count());
    }

    [Fact]
    public async Task Unselected_account_leaves_scoped_rule_disabled_instead_of_global()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var selection = ImportSelection.Defaults(plan) with
        {
            AccountItemIds = new HashSet<string>(StringComparer.Ordinal) { "Acc2", "Acc3" },
        };
        var result = await service.ApplyAsync(plan, selection, ct);

        var rule = harness.Store.Current.Rules.Single(r => r.Name == "Home quiet");
        Assert.False(rule.IsEnabled);
        Assert.Empty(rule.AccountScope);
        Assert.Contains(result.Rules.SelectMany(r => r.Notices), n => n.Code == ImportNoticeCodes.ApplyRuleScopeUnresolved);
    }

    [Fact]
    public async Task Alternative_settings_are_used_when_selected()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var selection = ImportSelection.Defaults(plan) with { UseAlternativeFor = new HashSet<string>(StringComparer.Ordinal) { "Acc1" } };
        await service.ApplyAsync(plan, selection, ct);

        var home = harness.Store.Current.Accounts.Single(a => a.DisplayName == "Home POP");
        Assert.Equal(new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls), home.Server);
    }

    [Fact]
    public async Task Changed_source_is_refused_at_apply_and_nothing_is_written()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        harness.Files.AddText(Path.Combine(DataFolder, "BlackList.dat"), "spam@example.com\r\nmore@example.com\r\n");

        await Assert.ThrowsAsync<ImportSourceChangedException>(() => service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct));
        Assert.Equal(0, harness.Store.SaveCount);
        Assert.Empty(harness.Ledger.Entries);
    }

    [Fact]
    public async Task Tampered_plan_cannot_import_credentials_or_active_rules()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var tampered = plan with
        {
            Accounts = [.. plan.Accounts.Select(a => a with
            {
                Settings = a.Settings with
                {
                    Authentication = a.Settings.Authentication with { PasswordReference = SecretReference.New() },
                },
            })],
            Rules = [.. plan.Rules.Select(r => r with { Rule = r.Rule with { Mode = RuleExecutionMode.Active, DestructiveActionsAuthorized = true } })],
        };
        await service.ApplyAsync(tampered, ImportSelection.Defaults(plan), ct);

        Assert.All(harness.Store.Current.Accounts, a => Assert.Null(a.Authentication.PasswordReference));
        Assert.All(harness.Store.Current.Rules, r =>
        {
            Assert.Equal(RuleExecutionMode.Simulation, r.Mode);
            Assert.False(r.DestructiveActionsAuthorized);
        });
    }

    [Fact]
    public async Task Invalid_account_is_reported_and_the_rest_is_imported()
    {
        var harness = PopManHarness();
        var target = new ConfigurationImportTarget(
            harness.Store,
            account => account.DisplayName == "Office IMAP" ? ["Rejected by the application validator."] : []);
        var service = harness.Service(target);
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var result = await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        var invalid = result.Accounts.Single(a => a.ItemId == "Acc3");
        Assert.Equal(ImportItemOutcome.Invalid, invalid.Outcome);
        Assert.Contains(invalid.Notices, n => n.Code == ImportNoticeCodes.AccountValidationFailed);
        Assert.Equal(2, harness.Store.Current.Accounts.Count);
    }

    [Fact]
    public async Task Ledger_write_failure_is_reported_but_the_import_is_kept()
    {
        var harness = PopManHarness();
        harness.Ledger.FailWrites = true;
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var result = await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        Assert.Contains(result.Notices, n => n.Code == ImportNoticeCodes.ApplyLedgerNotWritten);
        Assert.Equal(3, harness.Store.Current.Accounts.Count);

        // Accounts and rules are still recognized without the ledger, so repeating the import adds nothing.
        var replan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        Assert.All(replan.Accounts, a => Assert.Equal(ImportItemStatus.Duplicate, a.Status));
        Assert.All(replan.Rules, r =>
        {
            Assert.Equal(ImportItemStatus.Duplicate, r.Status);
            Assert.Contains(harness.Store.Current.Rules, existing => existing.Id == r.DuplicateOf);
        });

        var again = await service.ApplyAsync(replan, ImportSelection.Defaults(replan), ct);
        Assert.Equal(0, again.ImportedRuleCount);
        Assert.Equal(4, harness.Store.Current.Rules.Count);
    }

    [Fact]
    public async Task A_rule_that_differs_from_the_existing_ones_is_not_a_duplicate()
    {
        var harness = PopManHarness();
        harness.Ledger.FailWrites = true;
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        // The user later changed what one imported rule does; enabling or activating another does not matter.
        var config = harness.Store.Current;
        harness.Store.Current = config with
        {
            Rules = [.. config.Rules.Select(r => r.Name == "Home quiet"
                ? r with { Name = "Home quiet (edited)" }
                : r with { IsEnabled = false, Mode = RuleExecutionMode.Active })],
        };

        var replan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        Assert.NotEqual(ImportItemStatus.Duplicate, replan.Rules.Single(r => r.Rule.Name == "Home quiet").Status);
        Assert.Equal(3, replan.Rules.Count(r => r.Status == ImportItemStatus.Duplicate));
    }

    [Fact]
    public async Task Ledger_entry_is_ignored_once_the_imported_account_was_deleted()
    {
        var harness = PopManHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;
        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);

        // The user edits one imported account's host and deletes another.
        var config = harness.Store.Current;
        var edited = config.Accounts.Single(a => a.DisplayName == "Home POP");
        harness.Store.Current = config with
        {
            Accounts = [edited with { Server = edited.Server! with { Host = "pop.example.org" } }, config.Accounts.Single(a => a.DisplayName == "Office IMAP")],
        };

        var replan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);

        var home = replan.Accounts.Single(a => a.ItemId == "Acc1");
        Assert.Equal(ImportItemStatus.Duplicate, home.Status);
        Assert.Contains(home.Notices, n => n.Code == ImportNoticeCodes.AccountPreviouslyImported);
        Assert.NotEqual(ImportItemStatus.Duplicate, replan.Accounts.Single(a => a.ItemId == "Acc2").Status);
    }

    [Fact]
    public async Task Duplicates_inside_one_source_are_imported_once()
    {
        var harness = new ImportHarness();
        harness.Files.AddText(IniPath, Fixtures.Crlf("""
            [Accounts\Acc1]
            Name=A
            Protocol=POP3 TLS
            Server=pop.example.com
            Port=995
            User=same
            Pass=
            [Accounts\Acc2]
            Name=B
            Protocol=POP3 TLS
            Server=pop.example.com
            Port=995
            User=same
            Pass=

            """));
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;

        var plan = await service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct);
        Assert.Equal("Acc1", plan.Accounts[1].DuplicateOfItemId);

        var everything = ImportSelection.Defaults(plan) with { AccountItemIds = new HashSet<string>(StringComparer.Ordinal) { "Acc1", "Acc2" } };
        var result = await service.ApplyAsync(plan, everything, ct);

        Assert.Equal(1, result.ImportedAccountCount);
        Assert.Single(harness.Store.Current.Accounts);
    }

    [Fact]
    public async Task Read_rejects_unknown_sources_and_missing_files()
    {
        var harness = new ImportHarness();
        var service = harness.Service();
        var ct = TestContext.Current.CancellationToken;

        var missing = await Assert.ThrowsAsync<ImportSourceException>(() => service.ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, ct));
        Assert.Equal(ImportNoticeCodes.SourceFileMissing, missing.Code);

        var onlyPopMan = new ImportService([harness.PopMan()], harness.Target(), harness.Ledger, harness.Time, harness.ServiceLogger);
        await Assert.ThrowsAsync<ImportSourceException>(() => onlyPopMan.ReadAsync(ImportSourceLocation.ForThunderbirdProfile(IniPath), null, ct));
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        var harness = PopManHarness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Service().ReadAsync(ImportSourceLocation.ForPopManIniFile(IniPath), null, cts.Token));
        Assert.Equal(0, harness.Store.SaveCount);
    }

    [Fact]
    public async Task Discovery_combines_sources_without_reading_settings()
    {
        var harness = new ImportHarness();
        harness.Registry.Set("Settings", "UpdateInterval", 5u);
        var thunderbirdRoot = Path.Combine(harness.Environment.RoamingAppDataDirectory!, "Thunderbird");
        harness.Files.AddText(Path.Combine(thunderbirdRoot, "profiles.ini"), "[Profile0]\nName=p\nIsRelative=1\nPath=Profiles/p\nDefault=1\n");
        harness.Files.AddText(Path.Combine(thunderbirdRoot, "Profiles", "p", "prefs.js"), ThunderbirdImportTests.PrefsJs);

        var discovery = await harness.Service().DiscoverAsync(TestContext.Current.CancellationToken);

        Assert.Equal([ImportLocationKind.PopManRegistry, ImportLocationKind.ThunderbirdProfile], discovery.Candidates.Select(c => c.Kind));
        Assert.Equal(0, harness.Registry.ReadCount);
        Assert.DoesNotContain(harness.Files.OpenedFiles, p => p.EndsWith("prefs.js", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Thunderbird_import_end_to_end_into_the_json_configuration_store()
    {
        var harness = new ImportHarness();
        var profile = InMemoryImportFileSystem.PathOf("tb", "Profiles", "main");
        harness.Files.AddText(Path.Combine(profile, "prefs.js"), ThunderbirdImportTests.PrefsJs);
        var configPath = _temp.Combine("settings.json");
        using var store = new JsonConfigurationStore(configPath, TimeProvider.System, NullLogger<JsonConfigurationStore>.Instance);
        using var ledger = new JsonImportLedger(_temp.Combine("import-ledger.json"), NullLogger<JsonImportLedger>.Instance);
        var service = new ImportService([harness.Thunderbird()], new ConfigurationImportTarget(store), ledger, harness.Time, harness.ServiceLogger);
        var ct = TestContext.Current.CancellationToken;

        var plan = await service.ReadAsync(ImportSourceLocation.ForThunderbirdProfile(profile), null, ct);
        var result = await service.ApplyAsync(plan, ImportSelection.Defaults(plan), ct);
        Assert.Equal(4, result.ImportedAccountCount);

        var reloaded = await store.LoadAsync(ct);
        Assert.Equal(4, reloaded.Accounts.Count);
        Assert.Contains(reloaded.Accounts, a => a.Protocol == MailProtocol.GmailApi && a.Authentication.OAuth?.RegistrationId == "google");

        var ledgerText = await File.ReadAllTextAsync(_temp.Combine("import-ledger.json"), ct);
        Assert.DoesNotContain("example", ledgerText, StringComparison.Ordinal);
        Assert.DoesNotContain("@", ledgerText, StringComparison.Ordinal);
        Assert.DoesNotContain("//", ledgerText, StringComparison.Ordinal);

        // A second service instance (new process) reads the ledger and the configuration: nothing new.
        using var ledger2 = new JsonImportLedger(_temp.Combine("import-ledger.json"), NullLogger<JsonImportLedger>.Instance);
        var service2 = new ImportService([harness.Thunderbird()], new ConfigurationImportTarget(store), ledger2, harness.Time, harness.ServiceLogger);
        var replan = await service2.ReadAsync(ImportSourceLocation.ForThunderbirdProfile(profile), null, ct);
        Assert.All(replan.Accounts, a => Assert.Equal(ImportItemStatus.Duplicate, a.Status));
    }

    [Fact]
    public async Task Configuration_target_uses_the_write_gate_and_validates_the_commit()
    {
        var store = new InMemoryConfigurationStore();
        var entered = 0;
        var exited = 0;
        var target = new ConfigurationImportTarget(store, null, _ => { entered++; return Task.CompletedTask; }, () => exited++);
        var committed = 0;
        target.Committed += (_, _) => committed++;
        var ct = TestContext.Current.CancellationToken;

        var account = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "A",
            Protocol = MailProtocol.Imap,
            Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
        };
        await target.CommitAsync(new ImportCommit { AccountsToAdd = [account] }, ct);
        Assert.Equal((1, 1, 1), (entered, exited, committed));

        var active = new MailRule
        {
            Id = Guid.NewGuid(),
            Name = "r",
            Mode = RuleExecutionMode.Active,
            Conditions = new RuleConditionGroup { Conditions = [new RuleCondition { Field = RuleField.Subject, Operator = RuleOperator.Contains, Value = "x" }] },
            Actions = [new RuleAction { Kind = RuleActionKind.SuppressNotification }],
        };
        await Assert.ThrowsAsync<ImportValidationException>(() => target.CommitAsync(new ImportCommit { RulesToAdd = [active] }, ct));
        await Assert.ThrowsAsync<ImportValidationException>(() => target.CommitAsync(new ImportCommit { AccountsToAdd = [account] }, ct));
        var withSecret = account with
        {
            Id = AccountId.New(),
            Authentication = account.Authentication with { PasswordReference = SecretReference.New() },
        };
        await Assert.ThrowsAsync<ImportValidationException>(() => target.CommitAsync(new ImportCommit { AccountsToAdd = [withSecret] }, ct));
        var scoped = active with { Mode = RuleExecutionMode.Simulation, AccountScope = [AccountId.New()] };
        await Assert.ThrowsAsync<ImportValidationException>(() => target.CommitAsync(new ImportCommit { RulesToAdd = [scoped] }, ct));

        Assert.Single(store.Current.Accounts);
        Assert.Empty(store.Current.Rules);
        Assert.Equal(entered, exited);
        Assert.Throws<ArgumentException>(() => new ConfigurationImportTarget(store, null, _ => Task.CompletedTask, null));
    }

    [Fact]
    public async Task Json_ledger_round_trips_and_tolerates_corruption()
    {
        var path = _temp.Combine("ledger", "import-ledger.json");
        using var ledger = new JsonImportLedger(path, NullLogger<JsonImportLedger>.Instance);
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(await ledger.LoadAsync(ct));
        var entry = new ImportLedgerEntry("PopMan", "account", new string('a', 64), AccountId.New().ToString(), DateTimeOffset.UnixEpoch);
        await ledger.AppendAsync([entry], ct);
        Assert.Equal([entry], await ledger.LoadAsync(ct));

        await File.WriteAllTextAsync(path, "{ not json", ct);
        Assert.Empty(await ledger.LoadAsync(ct));

        await File.WriteAllTextAsync(path, "{\"schemaVersion\":99,\"entries\":[]}", ct);
        Assert.Empty(await ledger.LoadAsync(ct));
        await Assert.ThrowsAsync<IOException>(() => ledger.AppendAsync([entry], ct));
        Assert.Contains("99", await File.ReadAllTextAsync(path, ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_collection_registration_resolves_the_import_service()
    {
        var paths = new AppPaths("Product", _temp.Path, false, _temp.Combine("c"), _temp.Combine("d"), _temp.Combine("l"), _temp.Combine("s"));
        var services = new ServiceCollection().AddMailMonitorInfrastructure(paths).AddMailMonitorImport();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var service = provider.GetRequiredService<IImportService>();
        Assert.NotNull(service);
        Assert.Equal(2, provider.GetServices<IImportSource>().Count());
        Assert.IsType<ConfigurationImportTarget>(provider.GetRequiredService<IImportTarget>());

        // Registering twice does not duplicate the readers.
        services.AddMailMonitorImport();
        await using var provider2 = services.BuildServiceProvider();
        Assert.Equal(2, provider2.GetServices<IImportSource>().Count());
    }

    [Fact]
    public void Identity_key_normalizes_host_and_login()
    {
        var a = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "x",
            Protocol = MailProtocol.Imap,
            UserName = " User@Example.com ",
            Server = new ServerEndpoint("IMAP.Example.com.", 993, TransportSecurity.ImplicitTls),
        };
        var b = a with { UserName = "user@example.com", Server = new ServerEndpoint("imap.example.com", 143, TransportSecurity.StartTlsRequired) };

        Assert.Equal(ImportAccountIdentity.GetKey(a), ImportAccountIdentity.GetKey(b));
        Assert.NotEqual(ImportAccountIdentity.GetKey(a), ImportAccountIdentity.GetKey(b with { Protocol = MailProtocol.Pop3 }));
        Assert.Null(ImportAccountIdentity.GetKey(a with { Server = null }));
        Assert.Equal("gmailapi||x@gmail.com", ImportAccountIdentity.GetKey(a with { Protocol = MailProtocol.GmailApi, Server = null, EmailAddress = "X@gmail.com" }));
        _ = Substitute.For<IImportTarget>();
    }
}
