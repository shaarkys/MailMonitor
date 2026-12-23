using Avalonia.Controls.Notifications;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Services;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// In-window toasts through Avalonia's <see cref="WindowNotificationManager"/>: application messages and errors, and new
/// mail when Settings > Notifications says "inside the main window" (<see cref="NewMailNotificationService"/>). While the
/// main window is hidden in the tray, toasts are not visible; the tray tooltip still shows the unread count.
/// </summary>
internal sealed partial class InAppNotificationService : INotificationService, IUserNotifier
{
    private static readonly TimeSpan Expiration = TimeSpan.FromSeconds(8);

    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<InAppNotificationService> _logger;
    private INotificationManager? _manager;

    public InAppNotificationService(IUiDispatcher dispatcher, ILogger<InAppNotificationService> logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(logger);
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public bool IsSupported => true;

    /// <summary>Connects the toast host of the main window. Call on the UI thread.</summary>
    public void Attach(INotificationManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    public Task ShowAsync(NotificationContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        Show(content.Title, content.Body, NotificationType.Information);
        return Task.CompletedTask;
    }

    public void ShowInformation(string title, string message) => Show(title, message, NotificationType.Information);

    public void ShowError(string title, string message) => Show(title, message, NotificationType.Error);

    /// <summary>Shows an application message (operation failures and similar). Thread-safe.</summary>
    public void Show(string title, string body, NotificationType type)
    {
        _dispatcher.Post(() =>
        {
            if (_manager is not { } manager)
            {
                LogNoWindow(_logger);
                return;
            }

            manager.Show(new Notification(title, body, type, Expiration));
        });
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Notification dropped: the main window is not available yet")]
    private static partial void LogNoWindow(ILogger logger);
}
