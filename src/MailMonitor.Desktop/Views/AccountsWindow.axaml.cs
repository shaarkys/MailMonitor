using Avalonia.Controls;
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
}
