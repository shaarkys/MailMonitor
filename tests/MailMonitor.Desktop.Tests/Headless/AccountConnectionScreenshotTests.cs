using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>Connection details in the real accounts window: bindings (always) and screenshots (opt-in).</summary>
public sealed class AccountConnectionScreenshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task The_form_edits_the_server_and_shows_the_password_requirement()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var (window, viewModel) = await OpenAsync(environment, oauth: false);
        try
        {
            Assert.True(window.FindControl<TextBox>("HostBox")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Control>("ServerText")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Control>("NewPasswordBox")!.IsEffectivelyVisible);
            Assert.False(viewModel.HasUnsavedChanges);

            window.FindControl<TextBox>("HostBox")!.Text = "imap.example.net";
            window.FindControl<NumericUpDown>("PortBox")!.Value = 1993;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("imap.example.net", viewModel.SelectedItem!.Host);
            Assert.Equal(1993, viewModel.SelectedItem.Port);
            foreach (var name in new[] { "PasswordRequiredNote", "NewPasswordBox", "MailboxResetNote" })
            {
                Assert.True(window.FindControl<Control>(name)!.IsEffectivelyVisible, name);
            }

            Assert.False(window.FindControl<Control>("SavePasswordButton")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Control>("NotTestedNote")!.IsEffectivelyVisible);
            window.FindControl<TextBox>("NewPasswordBox")!.Text = "test only";
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<Control>("NotTestedNote")!.IsEffectivelyVisible);
        }
        finally
        {
            Close(window, viewModel);
        }
    }

    [AvaloniaFact]
    public async Task Switching_between_accounts_does_not_make_them_dirty()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: true, Ct);
        var (window, viewModel) = await OpenAsync(environment, oauth: false);
        try
        {
            foreach (var item in viewModel.Items.Concat(viewModel.Items.Reverse()).ToList())
            {
                viewModel.SelectedItem = item;
                Dispatcher.UIThread.RunJobs();
                Assert.All(viewModel.Items, i => Assert.False(i.IsDirty, i.OriginalName));
            }
        }
        finally
        {
            Close(window, viewModel);
        }
    }

    [AvaloniaTheory]
    [InlineData("en", "Dark")]
    [InlineData("cs", "Light")]
    public async Task Connection_form(string language, string theme)
    {
        Assert.SkipUnless(ScreenshotTests.Enabled, "Set MAILMONITOR_SCREENSHOTS=1 to render screenshots.");
        using var scope = new ScreenshotTests.UiScope(language, theme);
        var variant = $"{language}-{theme.ToLowerInvariant()}";
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var (window, viewModel) = await OpenAsync(environment, oauth: false);
        try
        {
            Save(window, $"accounts-connection-{variant}");

            viewModel.SelectedItem!.SelectedSecurity = viewModel.SelectedItem.SecurityOptions[1];
            Save(window, $"accounts-connection-port-{variant}");

            viewModel.SelectedItem.RevertEdits();
            viewModel.SelectedItem.Host = "imap.example.net";
            await viewModel.SaveCommand.ExecuteAsync(null);
            Save(window, $"accounts-connection-password-required-{variant}");
        }
        finally
        {
            Close(window, viewModel);
        }

        await using var second = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var (oauthWindow, oauthViewModel) = await OpenAsync(second, oauth: true);
        Save(oauthWindow, $"accounts-connection-oauth-{variant}");
        Close(oauthWindow, oauthViewModel);

        var dialog = MessageDialog.CreateConfirmation(
            Strings.Accounts_ResetConfirm_Title, UiCulture.Format(Strings.Accounts_ResetConfirm_Message, "Example"), Strings.Accounts_ResetConfirm_Button, isDestructive: true);
        dialog.Show();
        ScreenshotTests.Save(dialog, $"dialog-reset-mailbox-{variant}");
        dialog.Close();
    }

    private static void Save(AccountsWindow window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        window.FindControl<Border>("ConnectionCard")!.BringIntoView();
        ScreenshotTests.Save(window, name);
    }

    private static void Close(AccountsWindow window, AccountsViewModel viewModel)
    {
        viewModel.SelectedItem?.RevertEdits();
        window.Close();
    }

    private static async Task<(AccountsWindow Window, AccountsViewModel ViewModel)> OpenAsync(DemoEnvironment environment, bool oauth)
    {
        var accounts = environment.Services.GetRequiredService<IAccountService>();
        var account = await accounts.AddAsync(
            new AccountSettings
            {
                Id = default,
                DisplayName = "Example",
                Protocol = MailProtocol.Imap,
                EmailAddress = "jana.novakova@example.com",
                UserName = "jana.novakova@example.com",
                Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
                Authentication = oauth
                    ? new AuthenticationSettings { Kind = AuthenticationKind.OAuth2, OAuth = new OAuthAccountSettings { RegistrationId = "microsoft" } }
                    : new AuthenticationSettings { Kind = AuthenticationKind.Password },
                IsEnabled = false, // no network access
                Color = "#00838F",
            },
            Ct);
        if (!oauth)
        {
            await accounts.SetPasswordAsync(account.Id, Encoding.UTF8.GetBytes("test only"), Ct);
        }

        var viewModel = environment.Services.GetRequiredService<AccountsViewModel>();
        await viewModel.LoadAsync(Ct);
        viewModel.SelectedItem = viewModel.Items.Single(i => i.Id == account.Id);
        var window = new AccountsWindow { Height = 760 };
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, viewModel);
    }
}
