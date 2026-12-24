namespace MailMonitor.Core.Configuration;

/// <summary>
/// The sound names a notification can use. They stand for the operating system's own notification sounds; a name is never
/// a file path. An empty string means silent, null means "not chosen here".
/// </summary>
public static class NotificationSounds
{
    public const string Silent = "";
    public const string Mail = "mail";
    public const string Message = "message";
    public const string Reminder = "reminder";
    public const string General = "general";
    public const string Soft = "soft";

    /// <summary>Every name that can be chosen, the standard one first.</summary>
    public static IReadOnlyList<string> All { get; } = [Mail, Message, Reminder, General, Soft];

    /// <summary>The known name for <paramref name="name"/>; null and unknown names give the standard sound, empty stays silent.</summary>
    public static string Resolve(string? name) =>
        name is not null && name.Length == 0
            ? Silent
            : All.FirstOrDefault(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) ?? Mail;

    /// <summary>
    /// The sound of one announcement. A rule's named sound wins; a rule that asks for a sound without naming one is heard
    /// even when the account or the application is silent. Otherwise the account's choice, then the general one.
    /// </summary>
    public static string Choose(bool requestedByRule, string? ruleSound, string? accountSound, string? defaultSound)
    {
        if (requestedByRule && !string.IsNullOrEmpty(ruleSound))
        {
            return Resolve(ruleSound);
        }

        var sound = Resolve(accountSound ?? defaultSound);
        return requestedByRule && sound.Length == 0 ? Mail : sound;
    }
}
