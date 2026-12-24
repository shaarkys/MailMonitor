using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MailMonitor.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>Plays the operating system's notification sounds.</summary>
internal interface INotificationSoundPlayer
{
    bool IsSupported { get; }

    /// <summary>Starts a sound of <see cref="NotificationSounds"/> and returns; silent for an empty name. Never throws.</summary>
    void Play(string name);
}

/// <summary>
/// Plays the sounds the user chose in the Windows sound settings, by their system event name (never by a path), at the
/// volume of "System sounds". Nothing is played on other systems.
/// </summary>
internal sealed partial class NotificationSoundPlayer : INotificationSoundPlayer
{
    // mmsystem.h
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndAlias = 0x00010000;
    private const uint SndSystem = 0x00200000;

    private readonly ILogger<NotificationSoundPlayer> _logger;

    public NotificationSoundPlayer(ILogger<NotificationSoundPlayer> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>The Windows sound event of a name (HKCU\AppEvents\Schemes\Apps\.Default).</summary>
    internal static string EventName(string name) => NotificationSounds.Resolve(name) switch
    {
        NotificationSounds.Message => "Notification.IM",
        NotificationSounds.Reminder => "Notification.Reminder",
        NotificationSounds.General => "Notification.Default",
        NotificationSounds.Soft => "SystemNotification",
        _ => "Notification.Mail",
    };

    public void Play(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        // Opening the sound device can take a moment; never on the UI thread.
        _ = Task.Run(() =>
        {
            if (OperatingSystem.IsWindows())
            {
                PlayEvent(EventName(name));
            }
        });
    }

    [SupportedOSPlatform("windows")]
    private void PlayEvent(string eventName)
    {
        try
        {
            if (!PlaySound(eventName, 0, SndAlias | SndAsync | SndNoDefault | SndSystem))
            {
                LogNotPlayed(_logger, eventName);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LogFailed(_logger, ex.GetType().Name);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("winmm.dll", EntryPoint = "PlaySoundW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySound(string sound, nint module, uint flags);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The notification sound {EventName} was not played (no sound assigned in Windows, or no sound device)")]
    private static partial void LogNotPlayed(ILogger logger, string eventName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification sounds are not available ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
