using Avalonia.Controls;
using Avalonia.Threading;
using MailMonitor.Core.Accounts;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

internal sealed partial class AccountsWindow : Window
{
    public AccountsWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public void Attach(AccountsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
    }

    /// <summary>Selects the account and scrolls its View card into sight (navigation context menu).</summary>
    public void SelectAccount(AccountId accountId)
    {
        if (DataContext is AccountsViewModel viewModel && viewModel.SelectAccount(accountId))
        {
            Activate();
            Dispatcher.UIThread.Post(() => ViewCard.BringIntoView(), DispatcherPriority.Background);
        }
    }
}
