namespace MailMonitor.Desktop.Services;

/// <summary>Short, non-blocking messages to the user (operation results, background failures).</summary>
internal interface IUserNotifier
{
    void ShowInformation(string title, string message);

    void ShowError(string title, string message);
}
