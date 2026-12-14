using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MailMonitor.Desktop.Themes;

/// <summary>
/// Resource keys of the icon geometries in <c>Themes/Icons.axaml</c> that view models refer to.
/// Views reference the other icons directly with <c>{StaticResource Icon.*}</c>.
/// </summary>
internal static class IconKeys
{
    public const string AllAccounts = "Icon.MailMultiple";
    public const string Inbox = "Icon.Inbox";
    public const string Trash = "Icon.Delete";
    public const string Archive = "Icon.Archive";
    public const string Junk = "Icon.Junk";
    public const string Sent = "Icon.Send";
    public const string Drafts = "Icon.Drafts";
    public const string Folder = "Icon.Folder";
    public const string Error = "Icon.Error";
    public const string Sync = "Icon.Sync";
    public const string Pause = "Icon.Pause";
    public const string Play = "Icon.Play";
    public const string LockClosed = "Icon.LockClosed";
    public const string UnreadDot = "Icon.Circle";
    public const string NewMail = "Icon.MailUnread";
    public const string Unknown = "Icon.QuestionCircle";
    public const string Flagged = "Icon.FlagFilled";
    public const string Attachment = "Icon.Attach";
    public const string Pending = "Icon.Clock";
    public const string Confirmed = "Icon.CheckmarkCircle";
    public const string Failed = "Icon.DismissCircle";
    public const string Ambiguous = "Icon.Warning";
    public const string Mail = "Icon.Mail";
    public const string Server = "Icon.Server";
    public const string Pulse = "Icon.Pulse";
    public const string Save = "Icon.Save";

    /// <summary>Every key above (tests check that each one resolves to a geometry).</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        AllAccounts, Inbox, Trash, Archive, Junk, Sent, Drafts, Folder, Error, Sync, Pause, Play, LockClosed,
        UnreadDot, NewMail, Unknown, Flagged, Attachment, Pending, Confirmed, Failed, Ambiguous, Mail, Server, Pulse, Save,
    ];

    /// <summary>Looks up an icon geometry in the application resources; null for an unknown or null key.</summary>
    public static Geometry? Find(string? key) =>
        key is not null
        && Avalonia.Application.Current is { } application
        && application.TryGetResource(key, application.ActualThemeVariant, out var resource)
            ? resource as Geometry
            : null;
}

/// <summary>Converts an icon resource key (<see cref="IconKeys"/>) to its geometry for <c>PathIcon.Data</c>.</summary>
internal sealed class IconKeyConverter : IValueConverter
{
    public static IconKeyConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => IconKeys.Find(value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
