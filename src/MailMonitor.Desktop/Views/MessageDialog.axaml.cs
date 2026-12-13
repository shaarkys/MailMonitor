using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MailMonitor.Desktop.Views;

/// <summary>
/// Confirmation or information dialog. For destructive confirmations the Cancel button has the
/// initial focus, so pressing Enter never confirms by accident.
/// </summary>
internal sealed partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
        ConfirmButton.Click += (_, _) =>
        {
            Result = true;
            Close(true);
        };
        CancelButton.Click += (_, _) => Close(false);
    }

    /// <summary>True when the user confirmed (also available for non-modal use).</summary>
    public bool Result { get; private set; }

    public static MessageDialog CreateConfirmation(string title, string message, string confirmText, bool isDestructive)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;
        AutomationProperties.SetName(dialog.ConfirmButton, confirmText);
        if (isDestructive)
        {
            // A destructive confirmation is not the primary (accent) action and shows a warning icon.
            dialog.ConfirmButton.Classes.Remove("accent");
            dialog.DialogIcon.Data = Themes.IconKeys.Find(Themes.IconKeys.Ambiguous);
            dialog.DialogIcon.Classes.Remove("accentIcon");
            dialog.DialogIcon.Classes.Add("warning");
        }

        dialog.ConfirmButton.IsDefault = !isDestructive;
        dialog.CancelButton.IsDefault = isDestructive;
        dialog.Opened += (_, _) => (isDestructive ? dialog.CancelButton : dialog.ConfirmButton).Focus();
        return dialog;
    }

    public static MessageDialog CreateInformation(string title, string message, string closeText)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = closeText;
        dialog.ConfirmButton.IsDefault = true;
        AutomationProperties.SetName(dialog.ConfirmButton, closeText);
        dialog.CancelButton.IsVisible = false;
        dialog.Opened += (_, _) => dialog.ConfirmButton.Focus();
        return dialog;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        AutomationProperties.SetName(this, Title);
    }
}
