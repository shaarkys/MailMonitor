using System.Text;
using MailMonitor.Application.Notifications;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.Localization;

/// <summary>
/// Notification text in the UI language (English or Czech, with Czech plural forms). Sender and
/// subject are untrusted and pass through <see cref="NotificationTextSanitizer"/>; with
/// <see cref="NewMailNotification.HideDetails"/> neither appears.
/// </summary>
internal sealed class LocalizedNotificationTextFormatter : INotificationTextFormatter
{
    public const int MaxListedMessages = 3;

    public NotificationText Format(NewMailNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var count = notification.Messages.Count;
        var account = NotificationTextSanitizer.Clean(notification.AccountDisplayName, 60);
        var title = UiCulture.FormatCount(nameof(Strings.Notification_Title_One)[..^4], count, account);

        if (notification.HideDetails || count == 0)
        {
            return new NotificationText(title, UiCulture.FormatCount(nameof(Strings.Notification_Hidden_One)[..^4], count));
        }

        var body = new StringBuilder();
        foreach (var message in notification.Messages.Take(MaxListedMessages))
        {
            if (body.Length > 0)
            {
                body.Append('\n');
            }

            body.Append(SenderName(message.From)).Append(": ").Append(Subject(message));
        }

        if (count > MaxListedMessages)
        {
            body.Append('\n').Append(UiCulture.FormatCount(nameof(Strings.Notification_More_One)[..^4], count - MaxListedMessages));
        }

        return new NotificationText(title, body.ToString());
    }

    private static string SenderName(MailAddress? from)
    {
        if (from is null)
        {
            return Strings.Common_UnknownSender;
        }

        var name = NotificationTextSanitizer.Clean(from.DisplayName, 40);
        if (name.Length == 0)
        {
            name = NotificationTextSanitizer.Clean(from.Address, 40);
        }

        return name.Length == 0 ? Strings.Common_UnknownSender : name;
    }

    private static string Subject(MessageSummary message)
    {
        var subject = NotificationTextSanitizer.Clean(message.Subject, 100);
        return subject.Length == 0 ? Strings.Common_NoSubject : subject;
    }
}
