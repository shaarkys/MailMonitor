using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MailMonitor.Desktop.Services;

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
            Choice = UnsavedChangesChoice.Save;
            Close(true);
        };
        SecondaryButton.Click += (_, _) =>
        {
            Choice = UnsavedChangesChoice.Discard;
            Close(false);
        };
        CancelButton.Click += (_, _) => Close(false);
    }

    /// <summary>True when the user confirmed (also available for non-modal use).</summary>
    public bool Result { get; private set; }

    /// <summary>The check box of <see cref="ShowSkipOption"/> is checked.</summary>
    public bool SkipInFuture => SkipBox.IsChecked == true;

    /// <summary>The button of an unsaved-changes dialog the user chose; <see cref="UnsavedChangesChoice.Cancel"/> when closed otherwise.</summary>
    public UnsavedChangesChoice Choice { get; private set; }

    /// <summary>
    /// "Save changes?" with Save (primary, Enter), Don't save and Cancel (Esc, also the window's close button). Cancel keeps
    /// the user where they are.
    /// </summary>
    public static MessageDialog CreateUnsavedChanges(string title, string message, string saveText, string discardText)
    {
        var dialog = CreateConfirmation(title, message, saveText, isDestructive: false);
        dialog.DialogIcon.Data = Themes.IconKeys.Find(Themes.IconKeys.Save);
        dialog.SecondaryButton.Content = discardText;
        dialog.SecondaryButton.IsVisible = true;
        AutomationProperties.SetName(dialog.SecondaryButton, discardText);
        return dialog;
    }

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

    /// <summary>Adds an unchecked "don't ask again" check box.</summary>
    public void ShowSkipOption(string text)
    {
        SkipBox.Content = text;
        SkipBox.IsVisible = true;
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
