using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Delivers new-mail notifications as Settings > Notifications says: in the desktop popup, as a toast in the main window, or
/// not at all. Which messages are announced was already decided by the notification coordinator (rules, do-not-disturb,
/// per-account switch, ledger, hidden details). Application errors do not pass through here; they stay toasts in the main window.
/// </summary>
internal sealed partial class NewMailNotificationService : INotificationService, INotificationTester
{
    private readonly IConfigurationStore _configuration;
    private readonly NewMailPopupController _popup;
    private readonly InAppNotificationService _inApp;
    private readonly INotificationSoundPlayer _sounds;
    private readonly TimeProvider _time;
    private readonly ILogger<NewMailNotificationService> _logger;

    public NewMailNotificationService(
        IConfigurationStore configuration,
        NewMailPopupController popup,
        InAppNotificationService inApp,
        INotificationSoundPlayer sounds,
        TimeProvider timeProvider,
        ILogger<NewMailNotificationService> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(popup);
        ArgumentNullException.ThrowIfNull(inApp);
        ArgumentNullException.ThrowIfNull(sounds);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _popup = popup;
        _inApp = inApp;
        _sounds = sounds;
        _time = timeProvider;
        _logger = logger;
    }

    public bool IsSupported => true;

    public async Task ShowAsync(NotificationContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var general = (await _configuration.LoadAsync(cancellationToken).ConfigureAwait(false)).General;
        var sound = NotificationSounds.Resolve(content.SoundName);
        switch (general.NotificationPopup)
        {
            case NotificationPopupMode.None:
                // The sound is a separate choice: it can announce new mail without a popup.
                LogPopupOff(_logger);
                _popup.PlaySound(general, sound);
                break;
            case NotificationPopupMode.Desktop when content.NewMail is { } news:
                _popup.Show(news, general, sound);
                break;
            default:
                await _inApp.ShowAsync(content, cancellationToken).ConfigureAwait(false);
                _popup.PlaySound(general, sound);
                break;
        }
    }

    public void ShowTest(NotificationPopupMode mode, int seconds, bool hideDetails)
    {
        switch (mode)
        {
            case NotificationPopupMode.Desktop:
                _popup.ShowTest(CreateSample(hideDetails), seconds);
                break;
            case NotificationPopupMode.InWindow:
                _inApp.ShowInformation(
                    Strings.Popup_WindowTitle,
                    hideDetails ? Strings.Notification_Hidden_One : $"{Strings.Popup_Test_Sender}: {Strings.Settings_Preview_Subject1}");
                break;
        }
    }

    public bool SupportsSound => _sounds.IsSupported;

    public void PlaySound(string sound) => _sounds.Play(sound);

    private NewMailDetails CreateSample(bool hideDetails)
    {
        var account = AccountId.New();
        var now = _time.GetUtcNow();
        return new NewMailDetails(
            account,
            Strings.Settings_Preview_AccountPersonal,
            AccountColorPalette.Colors[0],
            MessageCount: 2,
            hideDetails
                ? []
                :
                [
                    new NewMailMessage(new MessageKey(account, "sample-1"), Strings.Popup_Test_Sender, Strings.Settings_Preview_Subject1, now),
                    new NewMailMessage(new MessageKey(account, "sample-2"), Strings.Popup_Test_Sender, Strings.Settings_Preview_Subject2, now.AddMinutes(-1)),
                ],
            hideDetails);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "New mail is not announced: the popup is turned off in the settings")]
    private static partial void LogPopupOff(ILogger logger);
}
