using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Rules;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>New accounts (wizard, demo, import) get the first palette colour no other account uses.</summary>
public sealed class DefaultAccountColorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ImportSourceLocation Ini = ImportSourceLocation.ForPopManIniFile(@"C:\Program Files\PopMan\PopMan.ini") with { IsDefault = true };

    [Fact]
    public async Task The_wizard_picks_an_unused_colour_when_none_was_chosen()
    {
        var fixture = new WizardFixture();
        fixture.Accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>(
            [Existing("#2E7D32"), Existing("#1565C0")]));
        using var vm = fixture.Create();
        Assert.Null(vm.SelectedColor);

        await vm.EnsureDefaultColorAsync();

        Assert.Equal("#C62828", vm.SelectedColor?.Hex);
        Assert.Equal("#C62828", vm.BuildAccount().Color);
    }

    [Fact]
    public async Task The_wizard_keeps_a_colour_the_user_chose()
    {
        var fixture = new WizardFixture();
        using var vm = fixture.Create();
        vm.SelectedColor = vm.Colors[5];

        await vm.EnsureDefaultColorAsync();

        Assert.Same(vm.Colors[5], vm.SelectedColor);
        await fixture.Accounts.DidNotReceiveWithAnyArgs().GetAccountsAsync(Ct);
    }

    [Fact]
    public async Task The_wizard_falls_back_to_the_first_colour_when_the_accounts_cannot_be_read()
    {
        var fixture = new WizardFixture();
        fixture.Accounts.GetAccountsAsync(Ct).ThrowsAsyncForAnyArgs(new IOException("locked"));
        using var vm = fixture.Create();

        await vm.EnsureDefaultColorAsync();

        Assert.Equal(AccountColorPalette.Colors[0], vm.SelectedColor?.Hex);
    }

    [Fact]
    public void Demo_accounts_get_distinct_palette_colours()
    {
        var accounts = DemoAccountSeeder.CreateDemoAccounts();

        Assert.Equal(AccountColorPalette.Colors.Take(3), accounts.Select(a => a.Color));
    }

    [Fact]
    public async Task Another_demo_account_gets_an_unused_colour()
    {
        var service = Substitute.For<IAccountService>();
        service.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>([.. DemoAccountSeeder.CreateDemoAccounts()]));
        service.AddAsync(default!, Ct).ReturnsForAnyArgs(call => Task.FromResult(call.Arg<AccountSettings>()));

        var added = await DemoAccountSeeder.AddDemoAccountAsync(service, Ct);

        Assert.Equal(AccountColorPalette.Colors[3], added.Color);
    }

    [Fact]
    public async Task Imported_accounts_without_a_colour_get_unused_colours_and_a_source_colour_wins()
    {
        var import = Substitute.For<IImportService>();
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Ct).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<AccountSettings>>([Existing("#2E7D32")]));
        using var vm = new ImportViewModel(import, Substitute.For<IDialogService>(), NullLogger<ImportViewModel>.Instance, accounts);
        var plan = Plan(
            Draft("Acc1", color: null, withAlternative: true),
            Draft("Acc2", color: "#FF0000"),
            Draft("Acc3", color: null),
            Draft("Acc4", color: null));

        var coloured = await vm.WithDefaultColorsAsync(plan, new HashSet<string>(["Acc1", "Acc2", "Acc3"]), Ct);

        Assert.Equal("#1565C0", coloured.Accounts[0].Settings.Color);
        Assert.Equal("#1565C0", coloured.Accounts[0].Alternative!.Color);
        Assert.Equal("#FF0000", coloured.Accounts[1].Settings.Color);
        Assert.Equal("#C62828", coloured.Accounts[2].Settings.Color);
        Assert.Null(coloured.Accounts[3].Settings.Color); // not selected: not imported
        Assert.Equal(plan.PlanId, coloured.PlanId);
        Assert.Equal(plan.Fingerprints, coloured.Fingerprints);
    }

    [Fact]
    public async Task Import_colours_start_at_the_palette_when_the_accounts_cannot_be_read()
    {
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Ct).ThrowsAsyncForAnyArgs(new IOException("locked"));
        using var vm = new ImportViewModel(Substitute.For<IImportService>(), Substitute.For<IDialogService>(), NullLogger<ImportViewModel>.Instance, accounts);

        var coloured = await vm.WithDefaultColorsAsync(Plan(Draft("Acc1", color: null)), new HashSet<string>(["Acc1"]), Ct);

        Assert.Equal(AccountColorPalette.Colors[0], coloured.Accounts[0].Settings.Color);
    }

    [Fact]
    public async Task Applying_an_import_sends_the_coloured_drafts()
    {
        var import = Substitute.For<IImportService>();
        import.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(new ImportDiscoveryResult([Ini], []));
        import.ReadAsync(default!, default, Ct).ReturnsForAnyArgs(Task.FromResult(Plan(Draft("Acc1", color: null))));
        ImportPlan? applied = null;
        import.ApplyAsync(default!, default!, Ct).ReturnsForAnyArgs(call =>
        {
            applied = call.Arg<ImportPlan>();
            return Task.FromResult(new ImportResult
            {
                PlanId = applied.PlanId,
                Accounts = [new ImportItemResult("Acc1", ImportItemOutcome.Imported, [])],
                Rules = [],
            });
        });
        using var vm = new ImportViewModel(import, Substitute.For<IDialogService>(), NullLogger<ImportViewModel>.Instance);
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;
        await vm.NextCommand.ExecuteAsync(null); // preview
        Assert.Equal(ImportPage.Preview, vm.Page);

        await vm.NextCommand.ExecuteAsync(null); // apply

        Assert.Equal(AccountColorPalette.Colors[0], applied?.Accounts[0].Settings.Color);
    }

    [Fact]
    public async Task Applying_an_import_asks_the_rules_to_reevaluate_the_cached_messages()
    {
        var import = Substitute.For<IImportService>();
        import.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(new ImportDiscoveryResult([Ini], []));
        import.ReadAsync(default!, default, Ct).ReturnsForAnyArgs(Task.FromResult(Plan(Draft("Acc1", color: null))));
        import.ApplyAsync(default!, default!, Ct).ReturnsForAnyArgs(call => Task.FromResult(new ImportResult
        {
            PlanId = call.Arg<ImportPlan>().PlanId,
            Accounts = [new ImportItemResult("Acc1", ImportItemOutcome.Imported, [])],
            Rules = [],
        }));
        var rules = Substitute.For<IRuleProcessingService>();
        using var vm = new ImportViewModel(import, Substitute.For<IDialogService>(), NullLogger<ImportViewModel>.Instance, rules: rules);
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;
        await vm.NextCommand.ExecuteAsync(null); // preview
        rules.DidNotReceive().RequestRecompute();

        await vm.NextCommand.ExecuteAsync(null); // apply

        rules.Received(1).RequestRecompute();
    }

    private static AccountSettings Existing(string color) => new()
    {
        Id = AccountId.New(),
        DisplayName = "Existing",
        Protocol = MailProtocol.Mock,
        Color = color,
    };

    private static ImportedAccountDraft Draft(string itemId, string? color, bool withAlternative = false)
    {
        var settings = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = itemId,
            Protocol = MailProtocol.Pop3,
            UserName = "user",
            Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
            Color = color,
        };
        return new ImportedAccountDraft
        {
            ItemId = itemId,
            SourceName = itemId,
            Settings = settings,
            Alternative = withAlternative ? settings with { Server = new ServerEndpoint("pop.example.com", 110, TransportSecurity.StartTlsRequired) } : null,
            RequiresPassword = true,
        };
    }

    private static ImportPlan Plan(params ImportedAccountDraft[] drafts) => new()
    {
        PlanId = Guid.NewGuid(),
        Location = Ini,
        CreatedUtc = DateTimeOffset.UnixEpoch,
        Fingerprints = [new ImportSourceFingerprint("PopMan.ini", new string('a', 64), 10)],
        Accounts = drafts,
    };
}
