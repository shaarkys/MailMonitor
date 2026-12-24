using MailMonitor.Application.Notifications;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.ViewModels;
using MailMonitor.Desktop.Views;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Owns the single desktop new-mail popup. Announcements that arrive before the shell called <see cref="Attach"/> wait
/// until then (they are already recorded as announced). While a full-screen application or presentation is active, or the
/// system's do not disturb is on, nothing is shown (each can be turned off in the settings); the messages stay new and count
/// in the tray. When the reason is over, one popup announces those the user has not seen meanwhile.
/// </summary>
internal sealed partial class NewMailPopupController : IDisposable
{
    /// <summary>How often the end of a full-screen application or do not disturb is looked for, only while messages are held back.</summary>
    internal static readonly TimeSpan HeldCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>Several accounts are usually checked together; their announcements make one sound.</summary>
    internal static readonly TimeSpan SoundInterval = TimeSpan.FromSeconds(5);

    private const int MaxWaiting = 100;

    /// <summary>Messages kept per account while held back; the count is always exact.</summary>
    private const int MaxHeldMessages = 100;

    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly IFullScreenDetector _fullScreen;
    private readonly ISystemDoNotDisturb _systemDoNotDisturb;
    private readonly ILogger<NewMailPopupController> _logger;
    private readonly INotificationSoundPlayer _sounds;
    private readonly List<(NewMailDetails News, string Sound)> _waiting = [];

    /// <summary>Held back, one entry per account.</summary>
    private readonly List<NewMailDetails> _held = [];

    /// <summary>The first sound that was held back with <see cref="_held"/>; empty = silent.</summary>
    private string _heldSound = NotificationSounds.Silent;
    private long? _lastSound;
    private GeneralSettings _settings = new();
    private INewMailPopupActions? _actions;
    private ITimer? _heldTimer;
    private bool _releasing;
    private NewMailPopupViewModel? _viewModel;
    private NewMailPopupWindow? _window;
    private bool _closed;

    public NewMailPopupController(
        IUiDispatcher dispatcher,
        TimeProvider timeProvider,
        IFullScreenDetector fullScreen,
        ISystemDoNotDisturb systemDoNotDisturb,
        INotificationSoundPlayer sounds,
        ILogger<NewMailPopupController> logger)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(fullScreen);
        ArgumentNullException.ThrowIfNull(systemDoNotDisturb);
        ArgumentNullException.ThrowIfNull(sounds);
        ArgumentNullException.ThrowIfNull(logger);
        _dispatcher = dispatcher;
        _time = timeProvider;
        _fullScreen = fullScreen;
        _systemDoNotDisturb = systemDoNotDisturb;
        _sounds = sounds;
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

        _actions = actions;
        _viewModel = new NewMailPopupViewModel(_dispatcher, _time, actions);
        _viewModel.Closed += (_, _) => CloseWindow();
        foreach (var (news, sound) in _waiting)
        {
            ShowCore(news, sound);
        }

        _waiting.Clear();
    }

    /// <summary>Shows or updates the popup. Thread-safe.</summary>
    /// <param name="news">The announcement.</param>
    /// <param name="settings">The saved settings: display time and when to hold the popup back.</param>
    /// <param name="sound">The sound to play when the popup appears; empty = silent.</param>
    public void Show(NewMailDetails news, GeneralSettings settings, string sound)
    {
        ArgumentNullException.ThrowIfNull(sound);
        ArgumentNullException.ThrowIfNull(news);
        ArgumentNullException.ThrowIfNull(settings);
        _dispatcher.Post(() =>
        {
            _settings = settings;
            ShowCore(news, sound);
        });
    }

    /// <summary>
    /// Plays the sound of an announcement that is shown elsewhere or not at all. It is silent in the same situations as the
    /// popup (full-screen application, system do not disturb). Thread-safe.
    /// </summary>
    public void PlaySound(GeneralSettings settings, string sound)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sound);
        _dispatcher.Post(() =>
        {
            _settings = settings;
            if (!_closed && !IsHeldBack())
            {
                PlaySoundCore(sound);
            }
        });
    }

    /// <summary>Shows sample content requested in the settings, whatever else is active. Thread-safe.</summary>
    /// <param name="news">The sample.</param>
    /// <param name="seconds">Display time; 0 = until closed.</param>
    public void ShowTest(NewMailDetails news, int seconds)
    {
        ArgumentNullException.ThrowIfNull(news);
        _dispatcher.Post(() =>
        {
            if (!_closed && _viewModel is not null)
            {
                Present(news, seconds, isTest: true);
            }
        });
    }

    /// <summary>The user has seen all new mail: nothing held back needs a popup any more. Call on the UI thread.</summary>
    public void DropHeld()
    {
        _held.Clear();
        _heldSound = NotificationSounds.Silent;
        StopHeldTimer();
    }

    /// <summary>Closes an open popup the saved settings no longer allow. Call on the UI thread.</summary>
    public void ApplySettings(GeneralSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        if (!settings.NotificationsEnabled
            || settings.NotificationPopup != NotificationPopupMode.Desktop
            || !settings.NotificationPopupSummaryAfterwards)
        {
            DropHeld();
        }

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
        _held.RemoveAll(h => h.AccountId == accountId);
        _viewModel?.RemoveAccount(accountId);
    }

    /// <summary>Closes the popup for good (application exit). Call on the UI thread.</summary>
    public void Shutdown()
    {
        _closed = true;
        _waiting.Clear();
        DropHeld();
        _viewModel?.Close();
    }

    public void Dispose()
    {
        _closed = true;
        StopHeldTimer();
        _viewModel?.Dispose();
    }

    private void ShowCore(NewMailDetails news, string sound)
    {
        if (_closed)
        {
            return;
        }

        if (_viewModel is null)
        {
            if (_waiting.Count < MaxWaiting)
            {
                _waiting.Add((news, sound));
            }

            return;
        }

        if (IsHeldBack())
        {
            LogHeldBack(_logger, news.MessageCount, _settings.NotificationPopupSummaryAfterwards);
            if (_settings.NotificationPopupSummaryAfterwards)
            {
                Hold(news);
                if (_heldSound.Length == 0)
                {
                    _heldSound = sound;
                }
            }

            return;
        }

        Present(news, _settings.NotificationPopupSeconds, isTest: false);
        PlaySoundCore(sound);
    }

    private void PlaySoundCore(string sound)
    {
        if (sound.Length == 0 || (_lastSound is { } last && _time.GetElapsedTime(last) < SoundInterval))
        {
            return;
        }

        _lastSound = _time.GetTimestamp();
        _sounds.Play(sound);
    }

    private bool IsHeldBack() =>
        (_settings.NotificationPopupRespectsFullScreen && _fullScreen.IsFullScreenActive())
        || (_settings.NotificationPopupRespectsSystemDoNotDisturb && _systemDoNotDisturb.IsActive());

    private void Hold(NewMailDetails news)
    {
        var index = _held.FindIndex(h => h.AccountId == news.AccountId);
        if (index < 0)
        {
            _held.Add(news);
        }
        else
        {
            var earlier = _held[index];
            _held[index] = news with
            {
                MessageCount = earlier.MessageCount + news.MessageCount,
                Messages = [.. earlier.Messages.Concat(news.Messages).OrderByDescending(m => m.ReceivedUtc).Take(MaxHeldMessages)],
                DetailsHidden = earlier.DetailsHidden || news.DetailsHidden,
            };
        }

        _heldTimer ??= _time.CreateTimer(_ => _dispatcher.Post(() => _ = ReleaseHeldAsync()), null, HeldCheckInterval, HeldCheckInterval);
    }

    /// <summary>Shows what was held back once nothing holds it back any more. Never throws.</summary>
    private async Task ReleaseHeldAsync()
    {
        if (_held.Count == 0)
        {
            StopHeldTimer();
            return;
        }

        if (_closed || _releasing || IsHeldBack())
        {
            return;
        }

        // The application's own quiet hours began meanwhile: they announce nothing, also not afterwards.
        var now = TimeOnly.FromDateTime(_time.GetLocalNow().DateTime);
        if (DoNotDisturbWindow.IsActive(_settings.DoNotDisturbFrom, _settings.DoNotDisturbUntil, now))
        {
            DropHeld();
            return;
        }

        _releasing = true;
        try
        {
            IReadOnlyCollection<MessageKey> handled = [];
            try
            {
                handled = await _actions!.GetHandledAsync([.. _held.SelectMany(h => h.Messages).Select(m => m.Key)]).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Rather announce a message that was already read than none at all.
                LogHandledFailed(_logger, ex.GetType().Name);
            }

            // Seen, closed, or held back again while the cache was asked; in the last case the timer tries again.
            if (_closed || _held.Count == 0 || IsHeldBack())
            {
                return;
            }

            var release = _held.ToList();
            var sound = _heldSound;
            var shown = false;
            DropHeld();
            foreach (var news in release)
            {
                var messages = news.Messages.Where(m => !handled.Contains(m.Key)).ToList();
                var count = news.MessageCount - (news.Messages.Count - messages.Count);
                if (count > 0)
                {
                    shown = true;
                    var hidden = news.DetailsHidden || _settings.HideNotificationDetails;
                    Present(
                        news with { MessageCount = count, Messages = hidden ? [] : messages, DetailsHidden = hidden },
                        _settings.NotificationPopupSeconds,
                        isTest: false);
                }
            }

            if (shown)
            {
                PlaySoundCore(sound);
            }
        }
        finally
        {
            _releasing = false;
        }
    }

    private void StopHeldTimer()
    {
        _heldTimer?.Dispose();
        _heldTimer = null;
    }

    private void Present(NewMailDetails news, int seconds, bool isTest)
    {
        var viewModel = _viewModel!;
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "New-mail popup held back for {Count} message(s): full-screen application, presentation or system do not disturb (summary afterwards: {Summary})")]
    private static partial void LogHeldBack(ILogger logger, int count, bool summary);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking which held-back messages were already read failed ({ErrorType})")]
    private static partial void LogHandledFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Showing the new-mail popup failed ({ErrorType})")]
    private static partial void LogShowFailed(ILogger logger, string errorType);
}
