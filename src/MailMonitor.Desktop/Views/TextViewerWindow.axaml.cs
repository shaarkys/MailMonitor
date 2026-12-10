using Avalonia.Automation;
using Avalonia.Controls;

namespace MailMonitor.Desktop.Views;

/// <summary>Read-only, selectable text (message headers, startup error details).</summary>
internal sealed partial class TextViewerWindow : Window
{
    public TextViewerWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public static TextViewerWindow Create(string title, string text)
    {
        var window = new TextViewerWindow { Title = title };
        window.ContentBox.Text = text;
        AutomationProperties.SetName(window.ContentBox, title);
        window.Opened += (_, _) => window.ContentBox.Focus();
        return window;
    }
}
