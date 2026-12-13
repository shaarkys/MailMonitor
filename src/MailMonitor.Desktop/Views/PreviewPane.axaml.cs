using Avalonia.Controls;

namespace MailMonitor.Desktop.Views;

/// <summary>Safe plain-text preview of one message (<see cref="ViewModels.PreviewViewModel"/>); used by the main window and the message windows.</summary>
internal sealed partial class PreviewPane : UserControl
{
    public PreviewPane()
    {
        InitializeComponent();
    }
}
