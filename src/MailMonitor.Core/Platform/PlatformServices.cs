namespace MailMonitor.Core.Platform;

/// <summary>Content of an OS notification. Privacy-sensitive fields are omitted when lock-screen privacy is on.</summary>
public sealed record NotificationContent(
    string Title,
    string Body,
    string? SoundName = null,
    bool ContainsSensitiveContent = true,
    string? ActivationArgument = null);

/// <summary>Native notification integration; implementations degrade gracefully where unsupported.</summary>
public interface INotificationService
{
    bool IsSupported { get; }

    Task ShowAsync(NotificationContent content, CancellationToken cancellationToken);
}

/// <summary>Automatic start after user login (per-user; never requires administrator rights).</summary>
public interface IAutoStartService
{
    bool IsSupported { get; }

    Task<bool> IsEnabledAsync(CancellationToken cancellationToken);

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken);
}

/// <summary>Opens an http/https URL in the default browser after the caller has validated it.</summary>
public interface IExternalLauncher
{
    Task<bool> OpenUrlAsync(Uri uri, CancellationToken cancellationToken);

    Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken);
}

/// <summary>Describes the current platform for diagnostics and graceful degradation.</summary>
public interface IPlatformInfo
{
    string OperatingSystem { get; }

    string Architecture { get; }

    bool SupportsTrayIcon { get; }
}
