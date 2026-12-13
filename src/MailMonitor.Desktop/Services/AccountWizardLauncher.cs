using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MailMonitor.Core.Accounts;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Shows the account wizard (<see cref="AccountWizardWindow"/>) modally over the active window and returns the account
/// the wizard saved, or null when the user cancelled. The wizard persists the account itself on Finish.
/// </summary>
internal sealed class AccountWizardLauncher : IAccountWizardLauncher
{
    private readonly Func<AccountWizardViewModel> _createViewModel;

    public AccountWizardLauncher(Func<AccountWizardViewModel> createViewModel)
    {
        ArgumentNullException.ThrowIfNull(createViewModel);
        _createViewModel = createViewModel;
    }

    public async Task<AccountSettings?> AddAccountAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var viewModel = _createViewModel();
        var window = new AccountWizardWindow();
        window.Attach(viewModel);
        using var registration = cancellationToken.Register(() => window.Close());

        if (ActiveWindow() is { } owner)
        {
            await window.ShowDialog(owner).ConfigureAwait(true);
        }
        else
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Show();
            await closed.Task.ConfigureAwait(true);
        }

        return viewModel.SavedAccount;
    }

    /// <summary>The focused visible window of the application (accounts window, main window), if any.</summary>
    private static Window? ActiveWindow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
        {
            return null;
        }

        return lifetime.Windows.FirstOrDefault(w => w is { IsActive: true, IsVisible: true })
            ?? (lifetime.MainWindow is { IsVisible: true } main ? main : null);
    }
}
