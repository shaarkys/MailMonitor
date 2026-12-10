using System.Globalization;
using System.Text;
using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Notifications;

/// <summary>English notification text. Lists up to <see cref="MaxListedMessages"/> messages.</summary>
public sealed class DefaultNotificationTextFormatter : INotificationTextFormatter
{
    public const int MaxListedMessages = 3;

    public NotificationText Format(NewMailNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var count = notification.Messages.Count;
        var account = NotificationTextSanitizer.Clean(notification.AccountDisplayName, 60);

        var title = count == 1
            ? $"New message – {account}"
            : string.Create(CultureInfo.InvariantCulture, $"{count} new messages – {account}");

        if (notification.HideDetails || count == 0)
        {
            return new NotificationText(title, count == 1 ? "You have a new message." : "You have new messages.");
        }

        var body = new StringBuilder();
        foreach (var message in notification.Messages.Take(MaxListedMessages))
        {
            if (body.Length > 0)
            {
                body.Append('\n');
            }

            body.Append(NotificationTextSanitizer.SenderName(message.From, 40))
                .Append(": ")
                .Append(SubjectOrPlaceholder(message));
        }

        if (count > MaxListedMessages)
        {
            body.Append('\n').Append(CultureInfo.InvariantCulture, $"…and {count - MaxListedMessages} more");
        }

        return new NotificationText(title, body.ToString());
    }

    private static string SubjectOrPlaceholder(MessageSummary message)
    {
        var subject = NotificationTextSanitizer.Clean(message.Subject, 100);
        return subject.Length == 0 ? "(no subject)" : subject;
    }
}

/// <summary>
/// Makes untrusted header text safe for OS notifications: strips control and bidirectional override
/// characters (used for spoofing), collapses whitespace and truncates.
/// </summary>
public static class NotificationTextSanitizer
{
    public static string Clean(string? value, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        var previousWasSpace = false;
        foreach (var c in value)
        {
            if (IsBidiControl(c) || (char.IsControl(c) && !char.IsWhiteSpace(c)))
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!previousWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
                continue;
            }

            previousWasSpace = false;
            builder.Append(c);
        }

        var cleaned = builder.ToString().TrimEnd();
        return cleaned.Length > maxLength ? string.Concat(cleaned.AsSpan(0, maxLength), "…") : cleaned;
    }

    /// <summary>Display name if present, otherwise the address; empty when unknown.</summary>
    public static string SenderName(MailAddress? from, int maxLength)
    {
        if (from is null)
        {
            return "(unknown sender)";
        }

        var name = Clean(from.DisplayName, maxLength);
        if (name.Length == 0)
        {
            name = Clean(from.Address, maxLength);
        }

        return name.Length == 0 ? "(unknown sender)" : name;
    }

    private static bool IsBidiControl(char c) =>
        c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u061C';
}
