using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>What the new-mail popup can do in the application.</summary>
internal interface INewMailPopupActions
{
    /// <summary>Shows the main window with the message selected in the list.</summary>
    /// <param name="key">The clicked message.</param>
    /// <param name="announced">All messages the popup knew, including <paramref name="key"/>; the list should contain them too.</param>
    Task ShowMessageAsync(MessageKey key, IReadOnlyList<MessageKey> announced);

    void OpenMainWindow();

    Task MarkAllSeenAsync();

    /// <summary>Those of the messages that need no announcement any more: read, deleted or moved away meanwhile.</summary>
    Task<IReadOnlyCollection<MessageKey>> GetHandledAsync(IReadOnlyList<MessageKey> keys);
}

/// <summary>
/// One line of the popup: a message (<see cref="Key"/> set), or an account with its count when details are hidden.
/// All texts are cleaned, single-line plain text.
/// </summary>
internal sealed record NewMailPopupRow(MessageKey? Key, IBrush AccountBrush, string Heading, string AccountName, string Text)
{
    /// <summary>Screen-reader text of the whole line.</summary>
    public string AccessibleName => string.Join(", ", new[] { Heading, AccountName, Text }.Where(t => t.Length > 0));
}

/// <summary>
/// The desktop new-mail popup (PopMan-like). Announcements that arrive while it is open are added to it, so there is never
/// more than one popup. It closes itself after the configured time; the time starts again after every update and after the
/// pointer left the popup. If any announcement in it has hidden details, the whole popup shows accounts and counts only.
/// All members are called on the UI thread.
/// </summary>
internal sealed partial class NewMailPopupViewModel : ObservableObject, IDisposable
{
    public const int MaxShownRows = 5;

    /// <summary>Longest automatic display time accepted from the configuration file.</summary>
    public const int MaxSeconds = 3600;

    /// <summary>Messages kept per account; the count is always exact.</summary>
    private const int MaxKeptMessages = 100;

    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _time;
    private readonly INewMailPopupActions _actions;
    private readonly AccountColorBrushes _brushes = new();
    private readonly List<AccountNews> _accounts = [];
    private ITimer? _timer;
    private TimeSpan _duration;
    private bool _isPointerOver;
    private bool _isTest;

    public NewMailPopupViewModel(IUiDispatcher dispatcher, TimeProvider timeProvider, INewMailPopupActions actions)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(actions);
        _dispatcher = dispatcher;
        _time = timeProvider;
        _actions = actions;
        Title = string.Empty;
        MoreText = string.Empty;
        Rows = [];
    }

    /// <summary>The popup closed (time elapsed, closed by the user, or nothing left to show); the view closes its window.</summary>
    public event EventHandler? Closed;

    public bool IsOpen { get; private set; }

    /// <summary>The popup currently shows sender and subject.</summary>
    public bool ShowsDetails => IsOpen && !DetailsHidden;

    [ObservableProperty]
    public partial string Title { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<NewMailPopupRow> Rows { get; private set; }

    /// <summary>"…and N more", or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore))]
    public partial string MoreText { get; private set; }

    public bool HasMore => MoreText.Length > 0;

    private bool DetailsHidden => _accounts.Any(a => a.DetailsHidden);

    private int TotalCount => _accounts.Sum(a => a.Count);

    /// <summary>Adds an announcement (opening the popup if needed) and restarts the display time.</summary>
    /// <param name="news">The announcement.</param>
    /// <param name="seconds">Display time; 0 or less = until closed.</param>
    /// <param name="isTest">Sample content from the settings: its commands only close the popup, and it never mixes with real mail.</param>
    public void Show(NewMailDetails news, int seconds, bool isTest = false)
    {
        ArgumentNullException.ThrowIfNull(news);
        if (isTest || _isTest)
        {
            _accounts.Clear();
        }

        _isTest = isTest;
        var account = _accounts.Find(a => a.Id == news.AccountId);
        if (account is null)
        {
            account = new AccountNews(news.AccountId);
            _accounts.Add(account);
        }

        account.Name = DisplayTextSanitizer.CleanSingleLine(news.AccountName, 100);
        account.Brush = AccountColorBrushes.Parse(news.AccountColor) is { } color ? _brushes.Solid(color) : AccountColorBrushes.Neutral;
        account.Count += news.MessageCount;
        account.DetailsHidden |= news.DetailsHidden;
        account.Messages.AddRange(news.Messages);
        account.Messages.Sort((x, y) => y.ReceivedUtc.CompareTo(x.ReceivedUtc));
        if (account.Messages.Count > MaxKeptMessages)
        {
            account.Messages.RemoveRange(MaxKeptMessages, account.Messages.Count - MaxKeptMessages);
        }

        _duration = seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(seconds, MaxSeconds));
        IsOpen = true;
        Refresh();
        RestartTimer();
    }

    /// <summary>The display time stands still while the pointer is over the popup.</summary>
    public void SetPointerOver(bool isOver)
    {
        _isPointerOver = isOver;
        RestartTimer();
    }

    /// <summary>
    /// Drops the lines of an account that was removed or switched to another mailbox; closes the popup when nothing is left.
    /// </summary>
    public void RemoveAccount(AccountId accountId)
    {
        if (_accounts.RemoveAll(a => a.Id == accountId) == 0)
        {
            return;
        }

        if (TotalCount <= 0)
        {
            Close();
        }
        else
        {
            Refresh();
        }
    }

    [RelayCommand]
    public void Close()
    {
        StopTimer();
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _isPointerOver = false;
        _isTest = false;
        _accounts.Clear();
        Rows = [];
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => StopTimer();

    /// <summary>
    /// A click on a line shows the message in the main window's list, together with the other announced messages, so the popup
    /// has done its job and closes. An account line opens the main window.
    /// </summary>
    [RelayCommand]
    private async Task OpenRowAsync(NewMailPopupRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (_isTest)
        {
            Close();
            return;
        }

        if (row.Key is not { } key)
        {
            OpenMainWindow();
            return;
        }

        List<MessageKey> announced = [.. _accounts.SelectMany(a => a.Messages).Select(m => m.Key)];
        Close();
        await _actions.ShowMessageAsync(key, announced).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenMainWindow()
    {
        var isTest = _isTest;
        Close();
        if (!isTest)
        {
            _actions.OpenMainWindow();
        }
    }

    [RelayCommand]
    private async Task MarkAllSeenAsync()
    {
        var isTest = _isTest;
        Close();
        if (!isTest)
        {
            await _actions.MarkAllSeenAsync().ConfigureAwait(true);
        }
    }

    private void Refresh()
    {
        var total = TotalCount;
        Title = UiCulture.FormatCount(nameof(Strings.Popup_Title_One)[..^4], total);
        int shown;
        if (DetailsHidden)
        {
            var accounts = _accounts.Where(a => a.Count > 0).Take(MaxShownRows).ToList();
            Rows = [.. accounts.Select(a => new NewMailPopupRow(
                null, a.Brush, a.Name, string.Empty, UiCulture.FormatCount(nameof(Strings.Popup_Title_One)[..^4], a.Count)))];
            shown = accounts.Sum(a => a.Count);
        }
        else
        {
            Rows = [.. _accounts
                .SelectMany(a => a.Messages.Select(m => (Account: a, Message: m)))
                .OrderByDescending(x => x.Message.ReceivedUtc)
                .Take(MaxShownRows)
                .Select(x => new NewMailPopupRow(
                    x.Message.Key,
                    x.Account.Brush,
                    Clean(x.Message.Sender, 80, Strings.Common_UnknownSender),
                    x.Account.Name,
                    Clean(x.Message.Subject, 200, Strings.Common_NoSubject)))];
            shown = Rows.Count;
        }

        MoreText = total > shown ? UiCulture.FormatCount(nameof(Strings.Notification_More_One)[..^4], total - shown) : string.Empty;
    }

    private static string Clean(string text, int maxLength, string placeholder)
    {
        var cleaned = DisplayTextSanitizer.CleanSingleLine(text, maxLength).Trim();
        return cleaned.Length > 0 ? cleaned : placeholder;
    }

    private void RestartTimer()
    {
        StopTimer();
        if (!IsOpen || _isPointerOver || _duration <= TimeSpan.Zero)
        {
            return;
        }

        // A tick that was already queued when the timer was replaced must not close the updated popup.
        ITimer? timer = null;
        timer = _time.CreateTimer(
            _ => _dispatcher.Post(() =>
            {
                if (timer is not null && ReferenceEquals(timer, _timer))
                {
                    Close();
                }
            }),
            null,
            _duration,
            Timeout.InfiniteTimeSpan);
        _timer = timer;
    }

    private void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private sealed class AccountNews(AccountId id)
    {
        public AccountId Id { get; } = id;

        public string Name { get; set; } = string.Empty;

        public IBrush Brush { get; set; } = AccountColorBrushes.Neutral;

        public int Count { get; set; }

        public bool DetailsHidden { get; set; }

        public List<NewMailMessage> Messages { get; } = [];
    }
}
