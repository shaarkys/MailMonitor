using MailMonitor.Core.Configuration;

namespace MailMonitor.Desktop.Services;

/// <summary>Shows a sample notification (Settings > Notifications) with the values chosen there, saved or not.</summary>
internal interface INotificationTester
{
    /// <param name="mode">Where the sample appears; nothing happens for <see cref="NotificationPopupMode.None"/>.</param>
    /// <param name="seconds">Display time of the desktop popup; 0 = until closed.</param>
    /// <param name="hideDetails">Show only counts and accounts.</param>
    void ShowTest(NotificationPopupMode mode, int seconds, bool hideDetails);
}
