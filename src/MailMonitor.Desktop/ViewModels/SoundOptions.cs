using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Resources;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Choices of the notification sound boxes (settings, account, rule).</summary>
internal static class SoundOptions
{
    /// <summary>"No sound" and every sound.</summary>
    public static Option<string?>[] General() =>
        [.. NotificationSounds.All.Select(s => new Option<string?>(s, Label(s))), new Option<string?>(NotificationSounds.Silent, Strings.Sound_None)];

    /// <summary>"As in Settings", then <see cref="General"/>.</summary>
    public static Option<string?>[] Account() => [new Option<string?>(null, Strings.Sound_AsInSettings), .. General()];

    /// <summary>"As in Settings" and every sound; a rule that plays a sound is never silent.</summary>
    public static Option<string?>[] Rule() =>
        [new Option<string?>(null, Strings.Sound_AsInSettings), .. NotificationSounds.All.Select(s => new Option<string?>(s, Label(s)))];

    /// <summary>The option of a stored name; unknown names play the standard sound and are shown as such.</summary>
    public static Option<string?> Find(IReadOnlyList<Option<string?>> options, string? name)
    {
        var value = name is null && options.Any(o => o.Value is null) ? null : NotificationSounds.Resolve(name);
        return options.FirstOrDefault(o => o.Value == value) ?? options[0];
    }

    private static string Label(string name) => name switch
    {
        NotificationSounds.Message => Strings.Sound_Message,
        NotificationSounds.Reminder => Strings.Sound_Reminder,
        NotificationSounds.General => Strings.Sound_General,
        NotificationSounds.Soft => Strings.Sound_Soft,
        _ => Strings.Sound_Mail,
    };
}
