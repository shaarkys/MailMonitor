using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Security;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Tests.Support;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MailMonitor.Desktop.Tests.Headless;

/// <summary>Keyboard behaviour of the accounts window: Enter in the new-password box saves the password, not the settings.</summary>
public sealed class AccountsKeyboardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task Enter_in_the_new_password_box_saves_the_password_and_not_the_settings()
    {
        var (window, viewModel, accounts) = await OpenAsync();
        try
        {
            viewModel.BeginChangePasswordCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.FindControl<Button>("SaveButton")!.IsDefault);

            var box = window.FindControl<TextBox>("NewPasswordBox")!;
            box.Focus();
            box.Text = "n3w-secret";
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await WaitUntilAsync(() => accounts.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAccountService.SetPasswordAsync)));

            await accounts.Received(1).SetPasswordAsync(viewModel.SelectedItem!.Id, Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
            await accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default);
            Assert.False(viewModel.SelectedItem!.IsChangingPassword);
            Assert.True(window.FindControl<Button>("SaveButton")!.IsDefault);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Escape_in_the_new_password_box_cancels_the_change()
    {
        var (window, viewModel, accounts) = await OpenAsync();
        try
        {
            viewModel.BeginChangePasswordCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var box = window.FindControl<TextBox>("NewPasswordBox")!;
            box.Focus();
            box.Text = "typed";
            Dispatcher.UIThread.RunJobs();

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewModel.SelectedItem!.IsChangingPassword);
            Assert.Equal(string.Empty, viewModel.SelectedItem.NewPassword);
            await accounts.DidNotReceiveWithAnyArgs().SetPasswordAsync(default, default, default);
            await accounts.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<(AccountsWindow Window, AccountsViewModel ViewModel, IAccountService Accounts)> OpenAsync()
    {
        var account = MainViewModelFixture.Account("Personal") with
        {
            Protocol = MailProtocol.Imap,
            Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
            Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password, PasswordReference = SecretReference.New() },
        };
        var accounts = Substitute.For<IAccountService>();
        accounts.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AccountSettings>>([account]));
        accounts.SetPasswordAsync(Arg.Any<AccountId>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(account));
        var secrets = Substitute.For<ISecretStore>();
        secrets.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "test", null)));
        var viewModel = new AccountsViewModel(accounts, Substitute.For<IDialogService>(), Substitute.For<IAccountWizardLauncher>(), Substitute.For<IConnectionTester>(), secrets, NullLogger<AccountsViewModel>.Instance);
        await viewModel.LoadAsync(Ct);
        var window = new AccountsWindow();
        window.Attach(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(viewModel.SelectedItem!.IsPasswordAccount);
        return (window, viewModel, accounts);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Yield();
        }

        Dispatcher.UIThread.RunJobs();
    }
}
