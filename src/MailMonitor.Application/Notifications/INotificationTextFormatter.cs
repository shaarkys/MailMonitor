using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Notifications;

/// <summary>
/// New-mail notification for one account and one synchronization cycle. <see cref="Messages"/> is
/// ordered newest first. Subjects and senders are untrusted server data.
/// </summary>
public sealed record NewMailNotification(
    AccountId AccountId,
    string AccountDisplayName,
    IReadOnlyList<MessageSummary> Messages,
    bool HideDetails);

/// <summary>Localized title and body of a notification.</summary>
public sealed record NotificationText(string Title, string Body);

/// <summary>
/// Produces notification text. The application registers <see cref="DefaultNotificationTextFormatter"/>
/// (English); the desktop shell registers a localized implementation. When
/// <see cref="NewMailNotification.HideDetails"/> is true, the text must not contain sender or subject.
/// </summary>
public interface INotificationTextFormatter
{
    NotificationText Format(NewMailNotification notification);
}
