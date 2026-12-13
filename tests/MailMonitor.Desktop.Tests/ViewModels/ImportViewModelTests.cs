using MailMonitor.Core.Accounts;
using MailMonitor.Core.Import;
using MailMonitor.Core.Rules;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MailMonitor.Desktop.Tests.ViewModels;

/// <summary>The import window's flow with a substituted import service: discovery, browse, preview, apply and failures.</summary>
public sealed class ImportViewModelTests
{
    private readonly IImportService _import = Substitute.For<IImportService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();

    private static readonly ImportSourceLocation DefaultIni = ImportSourceLocation.ForPopManIniFile(@"C:\Program Files\PopMan\PopMan.ini") with { IsDefault = true };

    public ImportViewModelTests()
    {
        _import.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(new ImportDiscoveryResult(
            [DefaultIni, ImportSourceLocation.ForThunderbirdProfile(@"C:\Users\u\AppData\Roaming\Thunderbird\Profiles\abc.default")],
            []));
        _import.ReadAsync(default!, default, Ct).ReturnsForAnyArgs(call => Task.FromResult(Plan(call.Arg<ImportSourceLocation>())));
        _import.ApplyAsync(default!, default!, Ct).ReturnsForAnyArgs(call =>
        {
            var plan = call.Arg<ImportPlan>();
            var selection = call.Arg<ImportSelection>();
            if (plan is null || selection is null)
            {
                // Reconfiguration calls of a test (ThrowsAsyncForAnyArgs) pass default arguments.
                return Task.FromResult<ImportResult>(null!);
            }

            return Task.FromResult(new ImportResult
            {
                PlanId = plan.PlanId,
                Accounts = [.. plan.Accounts.Select(a => new ImportItemResult(a.ItemId, selection.AccountItemIds.Contains(a.ItemId) ? ImportItemOutcome.Imported : ImportItemOutcome.NotSelected, []))],
                Rules = [.. plan.Rules.Select(r => new ImportItemResult(r.ItemId, selection.RuleItemIds.Contains(r.ItemId) ? ImportItemOutcome.Imported : ImportItemOutcome.NotSelected, []))],
                GeneralSettingsApplied = selection.ApplyGeneralSettings,
            });
        });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccountSettings Account(string name, AuthenticationKind kind, string host, int port, TransportSecurity security) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Pop3,
        UserName = "user",
        Server = new ServerEndpoint(host, port, security),
        Authentication = kind == AuthenticationKind.OAuth2
            ? new AuthenticationSettings { Kind = kind, OAuth = new() { RegistrationId = "microsoft" } }
            : new AuthenticationSettings { Kind = kind },
    };

    internal static ImportPlan Plan(ImportSourceLocation location) => new()
    {
        PlanId = Guid.NewGuid(),
        Location = location,
        CreatedUtc = DateTimeOffset.UnixEpoch,
        Accounts =
        [
            new ImportedAccountDraft
            {
                ItemId = "Acc1",
                SourceName = "Home",
                Settings = Account("Home", AuthenticationKind.Password, "pop.example.com", 110, TransportSecurity.StartTlsRequired),
                Alternative = Account("Home", AuthenticationKind.Password, "pop.example.com", 995, TransportSecurity.ImplicitTls),
                RequiresPassword = true,
                SecurityUpgraded = true,
                Notices = [ImportNotice.Warning(ImportNoticeCodes.AccountSecurityUpgraded), ImportNotice.Info(ImportNoticeCodes.AccountImplicitTlsAvailable, "995")],
            },
            new ImportedAccountDraft
            {
                ItemId = "Acc2",
                SourceName = "Outlook",
                Settings = Account("Outlook", AuthenticationKind.OAuth2, "outlook.office365.com", 995, TransportSecurity.ImplicitTls),
                RequiresSignIn = true,
                Notices = [ImportNotice.Warning(ImportNoticeCodes.AccountSignInRequired)],
            },
            new ImportedAccountDraft
            {
                ItemId = "Acc3",
                SourceName = "Existing",
                Settings = Account("Existing", AuthenticationKind.Password, "pop.other.example", 995, TransportSecurity.ImplicitTls),
                Status = ImportItemStatus.Duplicate,
                Notices = [ImportNotice.Warning(ImportNoticeCodes.AccountDuplicateExisting)],
            },
        ],
        Rules =
        [
            new ImportedRuleDraft
            {
                ItemId = "BlackList",
                Rule = new MailRule { Id = Guid.NewGuid(), Name = "Black list" },
                Notices = [ImportNotice.Warning(ImportNoticeCodes.RuleBlackListWasDelete), ImportNotice.Info(ImportNoticeCodes.RuleSimulationMode)],
            },
        ],
        GeneralSettings = new ImportedGeneralSettings { NotificationsEnabled = true },
        Notices = [ImportNotice.Info(ImportNoticeCodes.SourcePasswordsNotImported)],
        Unsupported = [new ImportUnsupportedItem { Category = "Plugin", Name = "Hotmail.dll", Reason = ImportNotice.Warning(ImportNoticeCodes.AccountProtocolUnsupported, "Hotmail") }],
    };

    private ImportViewModel Create() => new(_import, _dialogs, NullLogger<ImportViewModel>.Instance);

    [Fact]
    public async Task Discovery_lists_only_locations_of_the_chosen_source()
    {
        using var vm = Create();
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;

        var location = Assert.Single(vm.Locations);
        Assert.Same(location, vm.SelectedLocation);
        Assert.True(location.IsDefault);
        Assert.Equal(UiCulture.Format(Strings.Import_Location_Default, Strings.Import_Location_PopManIni), location.Title);
        Assert.Equal(Strings.Import_Title_PopMan, vm.Title);
        Assert.False(vm.NoLocationsFound);
        Assert.True(vm.NextCommand.CanExecute(null));
    }

    [Fact]
    public async Task Browse_adds_and_selects_the_chosen_profile_folder()
    {
        _dialogs.PickFolderAsync(Arg.Any<string>()).Returns(@"D:\Backup\Thunderbird\profile");
        using var vm = Create();
        vm.Start(ImportSourceKind.Thunderbird);
        await vm.DiscoveryTask;

        await vm.BrowseCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Locations.Count);
        Assert.Equal(@"D:\Backup\Thunderbird\profile", vm.SelectedLocation!.Location.Path);
        Assert.Equal(ImportLocationKind.ThunderbirdProfile, vm.SelectedLocation.Location.Kind);
        await _dialogs.DidNotReceiveWithAnyArgs().PickFileAsync(default!, default!, default!);
    }

    [Fact]
    public async Task Preview_shows_items_badges_and_localized_warnings_and_apply_sends_the_selection()
    {
        using var vm = Create();
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(ImportPage.Preview, vm.Page);
        await _import.Received(1).ReadAsync(DefaultIni, null, Arg.Any<CancellationToken>());
        var home = vm.Accounts.Single(a => a.Name == "Home");
        Assert.True(home.IsSelected);
        Assert.True(home.RequiresPassword);
        Assert.True(home.SecurityUpgraded);
        Assert.True(home.HasAlternative);
        Assert.Contains(home.Notices, n => n.Text == Strings.Import_Notice_AccountSecurityUpgraded && n.IsWarning);
        Assert.Contains(home.Notices, n => n.Text == UiCulture.Format(Strings.Import_Notice_WithArgument, Strings.Import_Notice_AccountImplicitTlsAvailable, "995"));
        var outlook = vm.Accounts.Single(a => a.Name == "Outlook");
        Assert.True(outlook.RequiresSignIn);
        var duplicate = vm.Accounts.Single(a => a.Name == "Existing");
        Assert.True(duplicate.IsDuplicate);
        Assert.False(duplicate.IsSelected);
        Assert.Equal(Strings.Import_AddAsNew, duplicate.SelectText);
        var rule = Assert.Single(vm.Rules);
        Assert.Contains(rule.Notices, n => n.Text == Strings.Import_Notice_RuleBlackListWasDelete);
        Assert.Contains(vm.PlanNotices, n => n.Text == Strings.Import_Notice_SourcePasswordsNotImported);
        Assert.Single(vm.UnsupportedItems);
        Assert.True(vm.HasGeneralSettings);
        Assert.True(vm.ApplyGeneralSettings);

        home.UseAlternative = true;
        duplicate.IsSelected = true;
        vm.ApplyGeneralSettings = false;
        await vm.NextCommand.ExecuteAsync(null);

        await _import.Received(1).ApplyAsync(
            Arg.Any<ImportPlan>(),
            Arg.Is<ImportSelection>(s =>
                s.AccountItemIds.SetEquals(new[] { "Acc1", "Acc2", "Acc3" })
                && s.UseAlternativeFor.SetEquals(new[] { "Acc1" })
                && s.RuleItemIds.SetEquals(new[] { "BlackList" })
                && !s.ApplyGeneralSettings
                && s.DuplicateActions.Count == 1
                && s.DuplicateActions["Acc3"] == ImportDuplicateAction.AddAsNew),
            Arg.Any<CancellationToken>());
        Assert.Equal(ImportPage.Result, vm.Page);
        Assert.NotNull(vm.Result);
        Assert.Equal(UiCulture.Format(Strings.Import_Result_Summary, 3, 1, 0), vm.ResultSummary);
        Assert.Contains(UiCulture.Format(Strings.Import_Result_NeedsPassword, "Home"), vm.AttentionAccounts);
        Assert.Contains(UiCulture.Format(Strings.Import_Result_NeedsSignIn, "Outlook"), vm.AttentionAccounts);
        Assert.True(vm.HasAttentionAccounts);

        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;
        vm.OpenAccountsCommand.Execute(null);
        Assert.True(closed);
        Assert.True(vm.OpenAccountsAfterClose);
    }

    [Fact]
    public async Task Nothing_selected_is_refused_without_calling_apply()
    {
        using var vm = Create();
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;
        await vm.NextCommand.ExecuteAsync(null);
        foreach (var account in vm.Accounts)
        {
            account.IsSelected = false;
        }

        vm.Rules.Single().IsSelected = false;
        vm.ApplyGeneralSettings = false;

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Import_Error_NothingSelected, vm.ErrorText);
        Assert.Equal(ImportPage.Preview, vm.Page);
        await _import.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task An_unreadable_source_shows_the_localized_reason()
    {
        _import.ReadAsync(default!, default, Ct).ThrowsAsyncForAnyArgs(new ImportSourceException(ImportNoticeCodes.SourceFileMissing, "missing"));
        using var vm = Create();
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(ImportPage.Source, vm.Page);
        Assert.Equal(UiCulture.Format(Strings.Import_Error_Read, Strings.Import_Notice_SourceFileMissing), vm.ErrorText);
    }

    [Fact]
    public async Task A_source_changed_after_preview_returns_to_the_source_page()
    {
        _import.ApplyAsync(default!, default!, Ct).ThrowsAsyncForAnyArgs(new ImportSourceChangedException());
        using var vm = Create();
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;
        await vm.NextCommand.ExecuteAsync(null);

        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(ImportPage.Source, vm.Page);
        Assert.Equal(Strings.Import_Error_SourceChanged, vm.ErrorText);
        Assert.Null(vm.Result);
    }

    [Fact]
    public async Task No_discovered_location_offers_browse()
    {
        _import.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(ImportDiscoveryResult.Empty);
        using var vm = Create();
        vm.Start(ImportSourceKind.Thunderbird);
        await vm.DiscoveryTask;

        Assert.True(vm.NoLocationsFound);
        Assert.False(vm.NextCommand.CanExecute(null));
        Assert.True(vm.BrowseCommand.CanExecute(null));
    }

    [Fact]
    public void Every_import_notice_code_has_a_localized_text()
    {
        var codes = typeof(ImportNoticeCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        foreach (var code in codes)
        {
            Assert.NotEqual(Strings.Import_Notice_Other, DisplayFormat.ImportNotice(ImportNotice.Info(code)));
        }

        Assert.Equal(Strings.Import_Notice_Other, DisplayFormat.ImportNotice(ImportNotice.Info("NoSuchCode")));
        Assert.Equal(
            UiCulture.Format(Strings.Import_Notice_WithLine, Strings.Import_Notice_RuleRegexInvalid, 12),
            DisplayFormat.ImportNotice(ImportNotice.Error(ImportNoticeCodes.RuleRegexInvalid, line: 12)));
    }
}
