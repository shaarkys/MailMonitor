using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

internal sealed partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        CancelButton.Click += (_, _) => Close();
    }

    public void Attach(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        viewModel.Saved += (_, _) => Close();
    }
}
