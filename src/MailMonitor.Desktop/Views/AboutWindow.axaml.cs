using Avalonia.Controls;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.ViewModels;

namespace MailMonitor.Desktop.Views;

/// <summary>Help > About: product identity, version and environment (<see cref="AboutViewModel"/>).</summary>
internal sealed partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
        var icon = AppIconFactory.Render(96);
        ProductIcon.Source = icon;
        Closed += (_, _) => icon.Dispose();
        Opened += (_, _) => CloseButton.Focus();
    }

    public void Attach(AboutViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
    }
}
