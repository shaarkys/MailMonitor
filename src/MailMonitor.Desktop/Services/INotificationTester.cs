using MailMonitor.Core.Configuration;

namespace MailMonitor.Desktop.Services;

/// <summary>Shows a sample notification (Settings > Notifications) with the values chosen there, saved or not.</summary>
internal interface INotificationTester
{
    /// <param name="mode">Where the sample appears; nothing happens for <see cref="NotificationPopupMode.None"/>.</param>
    /// <param name="seconds">Display time of the desktop popup; 0 = until closed.</param>
    /// <param name="hideDetails">Show only counts and accounts.</param>
    void ShowTest(NotificationPopupMode mode, int seconds, bool hideDetails);

    /// <summary>Notification sounds can be played on this system.</summary>
    bool SupportsSound { get; }

    /// <summary>Plays a sound of <see cref="NotificationSounds"/> right away.</summary>
    void PlaySound(string sound);
}
