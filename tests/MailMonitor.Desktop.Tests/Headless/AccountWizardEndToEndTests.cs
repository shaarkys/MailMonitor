using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using MailMonitor.Provider.Tests.FakeServers;
using MailMonitor.Providers.MailKit;
using MailMonitor.Security.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>
/// The account wizard in a real window over the real composition (MailKit providers, SQLite cache, account service,
/// volatile secret store), talking to the in-process fake IMAP server over TLS. The fake server's test-time certificate
/// is trusted only through <see cref="MailKitProviderOptions.AdditionalTrustedRoots"/>. Discovery is skipped with
/// "Configure manually", so nothing outside the machine is contacted.
/// </summary>
public sealed class AccountWizardEndToEndTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static void TrustFakeServer(MailKitProviderOptions options)
    {
        options.ConnectTimeout = TimeSpan.FromSeconds(20);
        options.OperationTimeout = TimeSpan.FromSeconds(20);
        options.AdditionalTrustedRoots.Add(TestCertificates.PublicPart(TestCertificates.Loopback));
    }

    [AvaloniaFact]
    public async Task The_wizard_tests_saves_and_then_monitors_a_real_imap_account()
    {
        await using var server = new FakeImapServer();
        server.AddMessage("INBOX", "From: Alice <alice@example.com>\r\nTo: user@example.com\r\nSubject: Hello from the fake server\r\n" +
            "Date: Mon, 07 Dec 2026 10:00:00 +0000\r\nMessage-ID: <e2e@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\nHi.\r\n");
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct, TrustFakeServer);
        var accounts = environment.Services.GetRequiredService<IAccountService>();
        var secrets = (InMemorySecretStore)environment.Services.GetRequiredService<ISecretStore>();
        using var viewModel = environment.Services.GetRequiredService<Func<AccountWizardViewModel>>()();
        var window = new AccountWizardWindow();
        bool? closedWith = null;
        window.Closed += (_, _) => closedWith = viewModel.SavedAccount is not null;
        window.Attach(viewModel);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.FindControl<TextBox>("EmailBox")!.Text = "user@example.com";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("user@example.com", viewModel.EmailAddress);

            viewModel.ConfigureManuallyCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<StackPanel>("SettingsPage")!.IsVisible);
            Assert.Equal("user@example.com", viewModel.UserName);
            viewModel.Host = "127.0.0.1";
            viewModel.Port = server.Port;
            window.FindControl<TextBox>("PasswordBox")!.Text = server.Password;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(server.Password, viewModel.Password);

            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.TestSucceeded, viewModel.TestDetail);
            Assert.True(window.FindControl<StackPanel>("TestPage")!.IsVisible);
            Assert.Empty(await accounts.GetAccountsAsync(Ct));
            Assert.Equal(0, secrets.Count);

            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WizardPage.Folders, viewModel.Page);
            Assert.Contains(viewModel.Folders, f => f.Id == "INBOX" && f.IsSelected);

            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WizardPage.Finish, viewModel.Page);
            window.FindControl<TextBox>("AccountNameBox")!.Text = "Fake IMAP";
            Dispatcher.UIThread.RunJobs();

            await viewModel.NextCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(closedWith);
            var saved = Assert.Single(await accounts.GetAccountsAsync(Ct));
            Assert.Equal("Fake IMAP", saved.DisplayName);
            Assert.Equal(MailProtocol.Imap, saved.Protocol);
            Assert.True(saved.IsEnabled);
            Assert.Equal(AccessMode.ReadOnly, saved.AccessMode);
            Assert.NotNull(saved.Authentication.PasswordReference);
            Assert.Equal(1, secrets.Count);

            // The saved account is monitored with the stored password.
            var main = environment.Services.GetRequiredService<MainWindowViewModel>();
            await environment.Services.GetRequiredService<ISyncCoordinator>().RefreshAsync(saved.Id, Ct);
            await main.InitializeAsync(Ct);
            Assert.Contains(main.Messages, m => m.Subject == "Hello from the fake server");
            main.Dispose();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task An_untrusted_certificate_is_shown_and_nothing_is_saved()
    {
        await using var server = new FakeImapServer();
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

            Assert.True(viewModel.TestFailed);
            Assert.Equal("CN=MailMonitor Test Server", viewModel.Certificate?.Subject);
            Assert.True(window.FindControl<Border>("CertificateCard")!.IsEffectivelyVisible);
            Assert.False(viewModel.NextCommand.CanExecute(null));
            Assert.False(server.Received("LOGIN"));
            Assert.Empty(await environment.Services.GetRequiredService<IAccountService>().GetAccountsAsync(Ct));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task The_main_window_offers_the_wizard_in_the_file_menu_and_the_empty_state()
    {
        await using var environment = await DemoEnvironment.CreateAsync(seedDemoAccounts: false, Ct);
        var viewModel = environment.Services.GetRequiredService<MainWindowViewModel>();
        await viewModel.InitializeAsync(Ct);
        var window = new MainWindow();
        try
        {
            window.Attach(viewModel, hideOnClose: () => false, hideOnMinimize: () => false, requestExit: () => { });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.Same(viewModel.AddAccountCommand, window.FindControl<MenuItem>("AddAccountMenuItem")!.Command);
            var addButton = window.FindControl<Button>("AddAccountButton")!;
            Assert.True(addButton.IsEffectivelyVisible);
            Assert.Same(viewModel.AddAccountCommand, addButton.Command);
            Assert.Contains("accent", addButton.Classes);
            Assert.DoesNotContain("accent", window.FindControl<Button>("AddDemoButton")!.Classes);
            // Without a selection "Delete permanently" is not offered at all.
            Assert.False(window.FindControl<MenuItem>("DeletePermanentlyMenuItem")!.IsVisible);
        }
        finally
        {
            window.CloseForExit();
            viewModel.Dispose();
        }
    }
}
