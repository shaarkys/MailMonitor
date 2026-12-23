using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Owns the single desktop new-mail popup. Announcements that arrive before the shell called <see cref="Attach"/> wait
/// until then (they are already recorded as announced). While a full-screen application or presentation is active nothing
/// is shown; the messages stay new and count in the tray.
/// </summary>
internal sealed partial class NewMailPopupController : IDisposable
{
    private const int MaxWaiting = 100;

    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly IFullScreenDetector _fullScreen;
    private readonly ILogger<NewMailPopupController> _logger;
    private readonly List<(NewMailDetails News, int Seconds)> _waiting = [];
    private NewMailPopupViewModel? _viewModel;
    private NewMailPopupWindow? _window;
    private bool _closed;

    public NewMailPopupController(IUiDispatcher dispatcher, TimeProvider timeProvider, IFullScreenDetector fullScreen, ILogger<NewMailPopupController> logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(fullScreen);
        ArgumentNullException.ThrowIfNull(logger);
        _dispatcher = dispatcher;
        _time = timeProvider;
        _fullScreen = fullScreen;
        _logger = logger;
    }

    /// <summary>The open popup window (tests), or null.</summary>
    internal NewMailPopupWindow? Window => _window;

    internal NewMailPopupViewModel? ViewModel => _viewModel;

    /// <summary>Connects the popup to the application and shows what arrived before. Call on the UI thread.</summary>
    public void Attach(INewMailPopupActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (_viewModel is not null)
        {
            throw new InvalidOperationException("The popup is already attached.");
        }

        _viewModel = new NewMailPopupViewModel(_dispatcher, _time, actions);
        _viewModel.Closed += (_, _) => CloseWindow();
        foreach (var (news, seconds) in _waiting)
        {
            ShowCore(news, seconds, isTest: false);
        }

        _waiting.Clear();
    }

    /// <summary>Shows or updates the popup. Thread-safe.</summary>
    /// <param name="news">The announcement.</param>
    /// <param name="seconds">Display time; 0 = until closed.</param>
    /// <param name="isTest">Sample content requested in the settings (shown regardless of full-screen applications).</param>
    public void Show(NewMailDetails news, int seconds, bool isTest = false)
    {
        ArgumentNullException.ThrowIfNull(news);
        _dispatcher.Post(() => ShowCore(news, seconds, isTest));
    }

    /// <summary>Closes an open popup the saved settings no longer allow. Call on the UI thread.</summary>
    public void ApplySettings(GeneralSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.NotificationsEnabled
            || settings.NotificationPopup != NotificationPopupMode.Desktop
            || (settings.HideNotificationDetails && _viewModel is { ShowsDetails: true }))
        {
            _viewModel?.Close();
        }
    }

    /// <summary>Drops what is shown or waiting for an account that was removed or switched to another mailbox. Call on the UI thread.</summary>
    public void RemoveAccount(AccountId accountId)
    {
        _waiting.RemoveAll(w => w.News.AccountId == accountId);
        _viewModel?.RemoveAccount(accountId);
    }

    /// <summary>Closes the popup for good (application exit). Call on the UI thread.</summary>
    public void Shutdown()
    {
        _closed = true;
        _waiting.Clear();
        _viewModel?.Close();
    }

    public void Dispose()
    {
        _closed = true;
        _viewModel?.Dispose();
    }

    private void ShowCore(NewMailDetails news, int seconds, bool isTest)
    {
        if (_closed)
        {
            return;
        }

        if (_viewModel is not { } viewModel)
        {
            if (!isTest && _waiting.Count < MaxWaiting)
            {
                _waiting.Add((news, seconds));
            }

            return;
        }

        if (!isTest && _fullScreen.IsFullScreenActive())
        {
            LogFullScreen(_logger, news.MessageCount);
            return;
        }

        try
        {
            viewModel.Show(news, seconds, isTest);
            if (_window is null)
            {
                var window = new NewMailPopupWindow { DataContext = viewModel };
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_window, window))
                    {
                        // Closed from outside (window manager): the content must not reappear with the next message.
                        _window = null;
                        viewModel.Close();
                    }
                };
                _window = window;
                window.Show();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShowFailed(_logger, ex.GetType().Name);
            viewModel.Close();
        }
    }

    private void CloseWindow()
    {
        if (_window is { } window)
        {
            _window = null;
            window.Close();
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "New-mail popup not shown for {Count} message(s): a full-screen application or presentation is active")]
    private static partial void LogFullScreen(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Showing the new-mail popup failed ({ErrorType})")]
    private static partial void LogShowFailed(ILogger logger, string errorType);
}
