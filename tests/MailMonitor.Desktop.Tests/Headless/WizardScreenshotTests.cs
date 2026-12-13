using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Provider.Tests.FakeServers;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// Screenshots of every account wizard page, the accounts window with a real IMAP account and the new dialogs. Real
/// connection tests run against the in-process fake IMAP server. Skipped unless <c>MAILMONITOR_SCREENSHOTS=1</c>.
/// </summary>
public sealed class WizardScreenshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    [InlineData("cs", "Dark")]
    [InlineData("en", "Light")]
    public async Task Wizard_pages(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var suffix = $"{language}-{theme.ToLowerInvariant()}";
        await using var server = new FakeImapServer();
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct, AccountWizardEndToEndTests.TrustFakeServer);
        using var viewModel = environment.Services.GetRequiredService<Func<AccountWizardViewModel>>()();
        var window = new AccountWizardWindow();
        window.Attach(viewModel);
        window.Show();
        try
        {
            viewModel.EmailAddress = "jana.novakova@example.com";
            viewModel.DisplayName = "Jana Nováková";
            ScreenshotTests.Save(window, $"wizard-1-address-{suffix}");

            viewModel.ShowDiscoveryResult(GenericResult());
            viewModel.Page = WizardPage.Results;
            ScreenshotTests.Save(window, $"wizard-2-results-{suffix}");

            viewModel.ShowDiscoveryResult(GoogleResult());
            ScreenshotTests.Save(window, $"wizard-2-results-google-{suffix}");

            viewModel.ShowDiscoveryResult(MicrosoftResult());
            ScreenshotTests.Save(window, $"wizard-2-results-microsoft-{suffix}");

            viewModel.ShowDiscoveryResult(GenericResult());
            viewModel.Page = WizardPage.Results;
            await viewModel.NextCommand.ExecuteAsync(null);
            viewModel.Password = "secret";
            ScreenshotTests.Save(window, $"wizard-3-settings-{suffix}");

            viewModel.SelectedProtocol = viewModel.ProtocolOptions.Single(o => o.Value == MailProtocol.Pop3);
            ScreenshotTests.Save(window, $"wizard-3-settings-pop3-{suffix}");

            viewModel.SelectedProtocol = viewModel.ProtocolOptions.Single(o => o.Value == MailProtocol.Imap);
            viewModel.Host = "127.0.0.1";
            viewModel.Port = server.Port;
            viewModel.UserName = server.UserName;
            viewModel.Password = server.Password;
            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.TestSucceeded, viewModel.TestDetail);
            ScreenshotTests.Save(window, $"wizard-4-test-success-{suffix}");

            await viewModel.NextCommand.ExecuteAsync(null);
            ScreenshotTests.Save(window, $"wizard-5-folders-{suffix}");

            await viewModel.NextCommand.ExecuteAsync(null);
            viewModel.AccountName = "Jana – práce";
            ScreenshotTests.Save(window, $"wizard-6-finish-{suffix}");

            viewModel.Page = WizardPage.Test;
            viewModel.ShowTestOutcome(viewModel.BuildAccount(), ConnectionTestOutcome.Failed(
                ProviderErrorCategory.AuthenticationFailed, "Authentication failed: [AUTHENTICATIONFAILED] Invalid credentials"));
            ScreenshotTests.Save(window, $"wizard-4-test-auth-{suffix}");

            viewModel.ShowTestOutcome(viewModel.BuildAccount(), ConnectionTestOutcome.Failed(
                ProviderErrorCategory.PolicyBlocked, "[ALERT] IMAP access is disabled for this account."));
            ScreenshotTests.Save(window, $"wizard-4-test-policy-{suffix}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Wizard_tls_failure(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var server = new FakeImapServer();
        // The fake server's certificate is NOT trusted here: the real provider rejects it.
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct, o => o.ConnectTimeout = TimeSpan.FromSeconds(20));
        using var viewModel = environment.Services.GetRequiredService<Func<AccountWizardViewModel>>()();
        var window = new AccountWizardWindow();
        window.Attach(viewModel);
        window.Show();
        try
        {
            viewModel.EmailAddress = "user@example.com";
            viewModel.ConfigureManuallyCommand.Execute(null);
            viewModel.Host = "127.0.0.1";
            viewModel.Port = server.Port;
            viewModel.Password = server.Password;
            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(viewModel.Certificate);
            ScreenshotTests.Save(window, $"wizard-4-test-tls-{language}-{theme.ToLowerInvariant()}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Accounts_window_with_a_tested_imap_account(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        await using var server = new FakeImapServer();
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct, AccountWizardEndToEndTests.TrustFakeServer);
        var accounts = environment.Services.GetRequiredService<IAccountService>();
        var added = await accounts.AddAsync(
            new AccountSettings
            {
                Id = default,
                DisplayName = "Fake IMAP",
                Protocol = MailProtocol.Imap,
                EmailAddress = server.UserName,
                UserName = server.UserName,
                Server = new ServerEndpoint("127.0.0.1", server.Port, TransportSecurity.ImplicitTls),
                Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
                AccessMode = AccessMode.ReadOnly,
                Color = "#00838F",
            },
            Ct);
        await accounts.SetPasswordAsync(added.Id, Encoding.UTF8.GetBytes(server.Password), Ct);

        var viewModel = environment.Services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        viewModel.SelectedItem = viewModel.Items.Single(i => i.Id == added.Id);
        var window = new AccountsWindow { Height = 1000 };
        window.Attach(viewModel);
        window.Show();
        try
        {
            ScreenshotTests.Save(window, $"accounts-imap-{language}-{theme.ToLowerInvariant()}");
            await viewModel.TestConnectionCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.SelectedItem!.TestSucceeded);
            ScreenshotTests.Save(window, $"accounts-imap-tested-{language}-{theme.ToLowerInvariant()}");
            viewModel.BeginChangePasswordCommand.Execute(null);
            ScreenshotTests.Save(window, $"accounts-imap-password-{language}-{theme.ToLowerInvariant()}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public void Delete_permanently_and_manage_confirmations(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var variant = theme.ToLowerInvariant();

        var delete = MessageDialog.CreateConfirmation(
            Strings.Confirm_DeletePermanently_Title,
            UiCulture.FormatCount(nameof(Strings.Confirm_DeletePermanently_Message_One)[..^4], 3, "Osobní (2), Seznam POP3 (1)"),
            Strings.Confirm_DeletePermanently_Button,
            isDestructive: true);
        delete.Show();
        ScreenshotTests.Save(delete, $"dialog-delete-permanently-{language}-{variant}");
        delete.Close();

        var manage = MessageDialog.CreateConfirmation(
            Strings.Accounts_ManageConfirmTitle,
            UiCulture.Format(Strings.Accounts_ManageConfirmMessage, "Seznam POP3") + Environment.NewLine + Environment.NewLine + Strings.Accounts_ManageConfirmPop3,
            Strings.Accounts_ManageConfirmButton,
            isDestructive: true);
        manage.Show();
        ScreenshotTests.Save(manage, $"dialog-manage-{language}-{variant}");
        manage.Close();
    }

    private static AccountDiscoveryResult GenericResult() => new()
    {
        EmailAddress = "jana.novakova@example.com",
        Domain = "example.com",
        RecognizedProviderId = null,
        Candidates =
        [
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.DomainAutoconfig,
                Protocol = MailProtocol.Imap,
                Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.Password],
                UserName = "jana.novakova@example.com",
                IsVerified = true,
                Recommended = true,
                Notes = [DiscoveryNoteKeys.DomainAsserted],
            },
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.DomainAutoconfig,
                Protocol = MailProtocol.Pop3,
                Server = new ServerEndpoint("pop.example.com", 995, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.Password],
                IsVerified = true,
            },
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.Guess,
                Protocol = MailProtocol.Imap,
                Server = new ServerEndpoint("mail.example.com", 143, TransportSecurity.StartTlsRequired),
                SupportedAuthentication = [AuthenticationKind.Password],
                Notes = [DiscoveryNoteKeys.GuessRequiresConnectionTest, DiscoveryNoteKeys.StartTlsOnly],
            },
        ],
        Steps =
        [
            new DiscoveryStep(DiscoverySource.BuiltInPreset, "example.com", DiscoveryStepOutcome.NotFound, null, 0),
            new DiscoveryStep(DiscoverySource.DomainAutoconfig, "autoconfig.example.com", DiscoveryStepOutcome.Found, null, 2),
            new DiscoveryStep(DiscoverySource.MxHeuristic, "example.com", DiscoveryStepOutcome.NotFound, null, 0),
            new DiscoveryStep(DiscoverySource.Ispdb, "autoconfig.thunderbird.net", DiscoveryStepOutcome.Skipped, null, 0),
        ],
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
                PresetId = "gmail",
                HelpUrl = "https://support.google.com/accounts/answer/185833",
                IsVerified = true,
                Recommended = true,
                Notes = [DiscoveryNoteKeys.GmailAppPasswordRequires2Sv],
            },
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.BuiltInPreset,
                Protocol = MailProtocol.Pop3,
                Server = new ServerEndpoint("pop.gmail.com", 995, TransportSecurity.ImplicitTls),
                SupportedAuthentication = [AuthenticationKind.OAuth2, AuthenticationKind.AppPassword],
                RequiresAppPassword = true,
                PresetId = "gmail",
                IsVerified = true,
                Notes = [DiscoveryNoteKeys.GmailEnablePop],
            },
        ],
        Steps = [new DiscoveryStep(DiscoverySource.BuiltInPreset, "gmail.com", DiscoveryStepOutcome.Found, null, 2)],
    };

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
                PresetId = "outlook-com",
                IsVerified = true,
                Recommended = true,
                Notes = [DiscoveryNoteKeys.OutlookEnableImapPop],
            },
            new DiscoveredConfiguration
            {
                Source = DiscoverySource.OAuthRegistry,
                Protocol = MailProtocol.MicrosoftGraph,
                SupportedAuthentication = [AuthenticationKind.OAuth2],
                OAuthRegistrationId = "microsoft",
                IsVerified = true,
            },
        ],
        Steps = [new DiscoveryStep(DiscoverySource.BuiltInPreset, "outlook.com", DiscoveryStepOutcome.Found, null, 1)],
    };
}
