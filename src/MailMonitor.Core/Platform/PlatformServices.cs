using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Platform;

/// <summary>
/// Content of a notification. Privacy-sensitive fields are omitted when lock-screen privacy is on.
/// <see cref="NewMail"/> carries the same announcement in structured form for implementations that draw their own
/// notification; implementations that only show text use <see cref="Title"/> and <see cref="Body"/>.
/// </summary>
public sealed record NotificationContent(
    string Title,
    string Body,
    string? SoundName = null,
    bool ContainsSensitiveContent = true,
    string? ActivationArgument = null,
    NewMailDetails? NewMail = null);

/// <summary>
/// The new messages of one account and one synchronization cycle. With hidden notification details
/// <see cref="DetailsHidden"/> is true and <see cref="Messages"/> is empty: only the count and the account are known.
/// </summary>
/// <param name="AccountId">The account.</param>
/// <param name="AccountName">Its display name, cleaned of control and bidirectional characters.</param>
/// <param name="AccountColor">Its effective colour (<c>#RRGGBB</c>), or null.</param>
/// <param name="MessageCount">Number of announced messages; may be larger than the number of listed ones.</param>
/// <param name="Messages">The newest messages, newest first (at most <see cref="MaxListedMessages"/>).</param>
/// <param name="DetailsHidden">Sender and subject were left out for privacy.</param>
public sealed record NewMailDetails(
    AccountId AccountId,
    string AccountName,
    string? AccountColor,
    int MessageCount,
    IReadOnlyList<NewMailMessage> Messages,
    bool DetailsHidden)
{
    public const int MaxListedMessages = 20;
}

/// <summary>
/// One announced message. Sender and subject are untrusted server data: single line, cleaned and truncated by the
/// producer, but to be shown as plain text only. Both are empty when unknown.
/// </summary>
public sealed record NewMailMessage(MessageKey Key, string Sender, string Subject, DateTimeOffset ReceivedUtc);

/// <summary>Shows new-mail notifications; implementations degrade gracefully where unsupported.</summary>
public interface INotificationService
{
    bool IsSupported { get; }

    Task ShowAsync(NotificationContent content, CancellationToken cancellationToken);
}

/// <summary>The real autostart registration, as found in the operating system.</summary>
public enum AutoStartState
{
    /// <summary>Nothing is registered (or autostart is not supported).</summary>
    Off = 0,

    /// <summary>This executable starts when the user signs in.</summary>
    On = 1,

    /// <summary>This executable is registered, but the user disabled the entry in the operating system (Windows: Task Manager).</summary>
    DisabledBySystem = 2,

    /// <summary>Another copy of the application is registered (<see cref="AutoStartStatus.RegisteredExecutable"/>).</summary>
    OtherExecutable = 3,
}

/// <param name="State">What is registered.</param>
/// <param name="StartsMinimized">The registered command starts the application minimized to the tray.</param>
/// <param name="RegisteredExecutable">The registered executable, or null when nothing (readable) is registered.</param>
public sealed record AutoStartStatus(AutoStartState State, bool StartsMinimized = false, string? RegisteredExecutable = null);

/// <summary>
/// Automatic start after user login (per-user; never requires administrator rights). Reading always returns the real state
/// of the operating system, never a remembered setting. Failures are thrown, never hidden.
/// </summary>
public interface IAutoStartService
{
    /// <summary>False where autostart cannot be registered; the option is then hidden and writes throw.</summary>
    bool IsSupported { get; }

    Task<AutoStartStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Registers the running executable (replacing an entry for another copy) or removes the registration, and returns the
    /// state found afterwards. An entry the user disabled in the operating system stays disabled: the result is then
    /// <see cref="AutoStartState.DisabledBySystem"/>.
    /// </summary>
    Task<AutoStartStatus> SetEnabledAsync(bool enabled, bool startMinimized, CancellationToken cancellationToken);

    /// <summary>
    /// Points an existing registration whose executable no longer exists at the running executable (keeping its minimized
    /// option). Does nothing in every other case. The caller calls it only while the autostart setting is on. True when repaired.
    /// </summary>
    Task<bool> RepairAsync(CancellationToken cancellationToken);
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
