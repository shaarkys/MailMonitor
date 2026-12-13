using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Configuration;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Import;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.ViewModels;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Infrastructure.Import;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of the OAuth sign-in pages of the wizard, the advanced OAuth registrations, the import window and the
/// accounts window with password/sign-in badges. No identity or mail server is contacted: the sign-in service is a
/// substitute where a configured registration is needed. Skipped unless <c>MAILMONITOR_SCREENSHOTS=1</c>.
/// </summary>
public sealed class IntegrationScreenshotTests
{
    private const string Skip = "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AccountDiscoveryResult MicrosoftResult() => new()
    {
        EmailAddress = "jana.novakova@outlook.com",
        Domain = "outlook.com",
        RecognizedProviderId = "outlook-com",
        OAuthRegistrationId = "microsoft",
        Candidates =
        [
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.BuiltInPreset,
                Protocol = MailProtocol.Imap,
                Server = new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.OAuth2],
                Recommended = true,
                IsVerified = true,
                OAuthRegistrationId = "microsoft",
            },
        ],
        Steps = [new DiscoveryStep(DiscoverySource.BuiltInPreset, "outlook.com", DiscoveryStepOutcome.Found, null, 1)],
    };

    private static AccountDiscoveryResult GoogleResult() => new()
    {
        EmailAddress = "jana.novakova@gmail.com",
        Domain = "gmail.com",
        RecognizedProviderId = "gmail",
        OAuthRegistrationId = "google",
        Candidates =
        [
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.BuiltInPreset,
                Protocol = MailProtocol.Imap,
                Server = new ServerEndpoint("imap.gmail.com", 993, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword],
                RequiresAppPassword = true,
                Recommended = true,
                IsVerified = true,
                OAuthRegistrationId = "google",
            },
        ],
        Steps = [new DiscoveryStep(DiscoverySource.BuiltInPreset, "gmail.com", DiscoveryStepOutcome.Found, null, 1)],
    };

    /// <summary>A sign-in service offering the registry's registrations as if they had client IDs.</summary>
    private static IOAuthSignInService ConfiguredSignIn(IServiceProvider services, string userRegistrationId)
    {
        var real = services.GetRequiredService<IOAuthSignInService>();
        var fake = Substitute.For<IOAuthSignInService>();
        fake.IsSignInSupported.Returns(true);
        fake.GetChoices(default, default).ReturnsForAnyArgs(call =>
        {
            var choices = real.GetChoices(call.ArgAt<OAuthProviderFamily>(0), call.ArgAt<MailProtocol>(1));
            return choices.Where(c => c.Registration.Id == userRegistrationId).Select(c => c with { CanSignIn = true }).ToList();
        });
        return fake;
    }

    private static async Task AddUserRegistrationAsync(IServiceProvider services, OAuthProviderFamily family, string id, string name)
    {
        var vm = ActivatorUtilities.CreateInstance<OAuthRegistrationsViewModel>(services);
        await vm.LoadAsync(Ct);
        vm.AddCommand.Execute(null);
        vm.SelectedProvider = vm.ProviderOptions.Single(o => o.Value == family);
        vm.EditId = id;
        vm.EditDisplayName = name;
        vm.EditClientId = family == OAuthProviderFamily.Google ? "123456789012-abcdef.apps.googleusercontent.com" : "4d2f1c3a-0b7e-4a1d-9c55-1f0e8b6a2d31";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.False(vm.HasError, vm.ErrorText);
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Wizard_oauth_pages(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var suffix = $"{language}-{theme.ToLowerInvariant()}";
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;

        // Not configured: the build has no client ID (real registry and sign-in service).
        using (var notConfigured = services.GetRequiredService<Func<AccountWizardViewModel>>()())
        {
            var window = new AccountWizardWindow();
            window.Attach(notConfigured);
            window.Show();
            notConfigured.EmailAddress = "jana.novakova@outlook.com";
            notConfigured.ShowDiscoveryResult(MicrosoftResult());
            notConfigured.Page = WizardPage.Results;
            ScreenshotTests.Save(window, $"wizard-oauth-microsoft-not-configured-{suffix}");
            window.Close();
        }

        // Configured: an advanced registration with a client ID.
        await AddUserRegistrationAsync(services, OAuthProviderFamily.Microsoft, "contoso", "Contoso Microsoft 365");
        await AddUserRegistrationAsync(services, OAuthProviderFamily.Google, "my-google", "My Google project");
        using (var configured = ActivatorUtilities.CreateInstance<AccountWizardViewModel>(services, ConfiguredSignIn(services, "contoso")))
        {
            var window = new AccountWizardWindow();
            window.Attach(configured);
            window.Show();
            configured.EmailAddress = "jana.novakova@outlook.com";
            configured.ShowDiscoveryResult(MicrosoftResult());
            configured.Page = WizardPage.Results;
            ScreenshotTests.Save(window, $"wizard-oauth-microsoft-configured-{suffix}");
            configured.StartOAuthCommand.Execute(null);
            ScreenshotTests.Save(window, $"wizard-oauth-signin-microsoft-{suffix}");
            window.Close();
        }

        using (var google = ActivatorUtilities.CreateInstance<AccountWizardViewModel>(services, ConfiguredSignIn(services, "my-google")))
        {
            var window = new AccountWizardWindow();
            window.Attach(google);
            window.Show();
            google.EmailAddress = "jana.novakova@gmail.com";
            google.ShowDiscoveryResult(GoogleResult());
            google.Page = WizardPage.Results;
            ScreenshotTests.Save(window, $"wizard-oauth-google-results-{suffix}");
            google.StartAdvancedOAuthCommand.Execute(null);
            ScreenshotTests.Save(window, $"wizard-oauth-signin-google-advanced-{suffix}");
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Settings_and_oauth_registrations(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var suffix = $"{language}-{theme.ToLowerInvariant()}";
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var services = environment.Services;

        var settings = new SettingsViewModel(
            services.GetRequiredService<ConfigurationUpdater>(),
            services.GetRequiredService<ISyncCoordinator>(),
            _ => { },
            services.GetRequiredService<ILogger<SettingsViewModel>>(),
            () => Task.CompletedTask);
        await settings.LoadAsync(Ct);
        var settingsWindow = new SettingsWindow { Height = 760 };
        settingsWindow.Attach(settings);
        settingsWindow.Show();
        Dispatcher.UIThread.RunJobs();
        settingsWindow.FindControl<Border>("OAuthCard")!.BringIntoView();
        ScreenshotTests.Save(settingsWindow, $"settings-oauth-card-{suffix}");
        settingsWindow.Close();

        await AddUserRegistrationAsync(services, OAuthProviderFamily.Microsoft, "contoso", "Contoso Microsoft 365");
        var vm = ActivatorUtilities.CreateInstance<OAuthRegistrationsViewModel>(services);
        await vm.LoadAsync(Ct);
        var window = new OAuthRegistrationsWindow();
        window.Attach(vm);
        window.Show();
        try
        {
            vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "microsoft");
            ScreenshotTests.Save(window, $"oauth-registrations-builtin-{suffix}");

            vm.SelectedRegistration = vm.Registrations.Single(r => r.Id == "contoso");
            ScreenshotTests.Save(window, $"oauth-registrations-user-{suffix}");

            await vm.EditCommand.ExecuteAsync(null);
            ScreenshotTests.Save(window, $"oauth-registrations-edit-microsoft-{suffix}");
            vm.CancelEditCommand.Execute(null);

            vm.AddCommand.Execute(null);
            vm.SelectedProvider = vm.ProviderOptions.Single(o => o.Value == OAuthProviderFamily.Google);
            vm.EditDisplayName = "My Google project";
            vm.EditClientId = "123456789012-abcdef.apps.googleusercontent.com";
            ScreenshotTests.Save(window, $"oauth-registrations-edit-google-{suffix}");

            vm.SelectedProvider = vm.ProviderOptions.Single(o => o.Value == OAuthProviderFamily.Other);
            vm.EditDisplayName = "Example Mail";
            vm.EditAuthorizationEndpoint = "http://auth.example.com/authorize";
            vm.EditTokenEndpoint = "https://auth.example.com/token";
            vm.EditImapHosts = "imap.example.com";
            vm.EditScopes = "mail.read";
            await vm.SaveEditCommand.ExecuteAsync(null);
            ScreenshotTests.Save(window, $"oauth-registrations-edit-generic-error-{suffix}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Import_window_pages(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var suffix = $"{language}-{theme.ToLowerInvariant()}";
        var import = Substitute.For<IImportService>();
        var ini = ImportSourceLocation.ForPopManIniFile(@"C:\Program Files (x86)\PopMan\PopMan.ini") with { IsDefault = true };
        import.DiscoverAsync(Arg.Any<CancellationToken>()).Returns(new ImportDiscoveryResult(
            [ini, new ImportSourceLocation { Source = ImportSourceKind.PopMan, Kind = ImportLocationKind.PopManRegistry, Label = "HKCU" }],
            []));
        import.ReadAsync(default!, default, Ct).ReturnsForAnyArgs(call => Task.FromResult(ImportViewModelTests.Plan(call.Arg<ImportSourceLocation>() ?? ini)));
        import.ApplyAsync(default!, default!, Ct).ReturnsForAnyArgs(call =>
        {
            var plan = call.Arg<ImportPlan>();
            var selection = call.Arg<ImportSelection>();
            return Task.FromResult(new ImportResult
            {
                PlanId = plan.PlanId,
                Accounts = [.. plan.Accounts.Select(a => new ImportItemResult(a.ItemId, selection.AccountItemIds.Contains(a.ItemId) ? ImportItemOutcome.Imported : ImportItemOutcome.SkippedDuplicate, []))],
                Rules = [.. plan.Rules.Select(r => new ImportItemResult(r.ItemId, ImportItemOutcome.Imported, []))],
                GeneralSettingsApplied = selection.ApplyGeneralSettings,
                Notices = [ImportNotice.Warning(ImportNoticeCodes.ApplyRuleScopeUnresolved)],
            });
        });

        using var vm = new ImportViewModel(import, Substitute.For<IDialogService>(), Substitute.For<ILogger<ImportViewModel>>());
        vm.Start(ImportSourceKind.PopMan);
        await vm.DiscoveryTask;
        var window = new ImportWindow();
        window.Attach(vm);
        window.Show();
        try
        {
            ScreenshotTests.Save(window, $"import-source-{suffix}");
            await vm.NextCommand.ExecuteAsync(null);
            ScreenshotTests.Save(window, $"import-preview-{suffix}");
            window.FindControl<Border>("RulesCard")!.BringIntoView();
            ScreenshotTests.Save(window, $"import-preview-rules-{suffix}");
            await vm.NextCommand.ExecuteAsync(null);
            ScreenshotTests.Save(window, $"import-result-{suffix}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Accounts_window_with_sign_in_and_password_badges(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, Skip);
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var suffix = $"{language}-{theme.ToLowerInvariant()}";
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var services = environment.Services;
        await AddUserRegistrationAsync(services, OAuthProviderFamily.Microsoft, "contoso", "Contoso Microsoft 365");

        // As left by an import: no password stored, no sign-in yet.
        var target = services.GetRequiredService<ConfigurationImportTarget>();
        var outlook = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Outlook (PopMan)",
            Protocol = MailProtocol.Imap,
            EmailAddress = "jana.novakova@outlook.com",
            UserName = "jana.novakova@outlook.com",
            Server = new ServerEndpoint("outlook.office365.com", 993, TransportSecurity.ImplicitTls),
            IsEnabled = false,
            Color = "#1565C0",
            Authentication = new AuthenticationSettings
            {
                Kind = AuthenticationKind.OAuth2,
                OAuth = new OAuthAccountSettings { RegistrationId = "contoso", Mode = OAuthConfigurationMode.Advanced },
            },
        };
        var pop = new AccountSettings
        {
            Id = AccountId.New(),
            DisplayName = "Seznam (PopMan)",
            Protocol = MailProtocol.Pop3,
            EmailAddress = "jana.novakova@seznam.cz",
            UserName = "jana.novakova@seznam.cz",
            Server = new ServerEndpoint("pop3.seznam.cz", 995, TransportSecurity.ImplicitTls),
            IsEnabled = false,
            Color = "#C62828",
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
        };
        await target.CommitAsync(new ImportCommit { AccountsToAdd = [outlook, pop] }, Ct);

        var viewModel = services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        viewModel.SelectedItem = viewModel.Items.Single(i => i.Id == outlook.Id);
        var window = new AccountsWindow { Height = 1100 };
        window.Attach(viewModel);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.FindControl<DockPanel>("SignInPanel")!.BringIntoView();
            ScreenshotTests.Save(window, $"accounts-oauth-sign-in-needed-{suffix}");
            viewModel.SelectedItem = viewModel.Items.Single(i => i.Id == pop.Id);
            ScreenshotTests.Save(window, $"accounts-password-needed-{suffix}");
        }
        finally
        {
            window.Close();
        }
    }
}
