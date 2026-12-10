using Avalonia.Controls;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

internal sealed partial class DiagnosticsWindow : Window
{
    public DiagnosticsWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public void Attach(DiagnosticsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
    }
}
