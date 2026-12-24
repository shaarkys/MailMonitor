using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Themes;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Node of the account/folder navigation tree.</summary>
internal abstract partial class NavigationNodeViewModel : ObservableObject
{
    public ObservableCollection<NavigationNodeViewModel> Children { get; } = [];

    public abstract string Name { get; }

    /// <summary>Account filter of the message list; null means every account.</summary>
    public virtual AccountId? AccountId => null;

    /// <summary>Folder filter of the message list; null means the whole account.</summary>
    public virtual string? FolderId => null;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value) => OnExpandedChanged(value);

    protected virtual void OnExpandedChanged(bool expanded)
    {
    }
}

/// <summary>"All accounts" unified inbox.</summary>
internal sealed partial class AllAccountsNodeViewModel : NavigationNodeViewModel
{
    public override string Name => Strings.Nav_AllAccounts;

    public bool HasUnread => UnreadCount > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText), nameof(HasUnread))]
    public partial int UnreadCount { get; set; }

    public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>New (not yet seen) messages of every account.</summary>
    [ObservableProperty]
    public partial int NewCount { get; set; }
}

/// <summary>
/// An account with its status, unread count and lazily loaded folders. In <see cref="FolderDisplayMode.FolderTree"/> the
/// monitored folders (<see cref="MonitoredFolderSelection"/>) are shown as children; in <see cref="FolderDisplayMode.Flat"/>
/// the node has no children and lists the messages of every monitored folder itself.
/// </summary>
internal sealed partial class AccountNodeViewModel : NavigationNodeViewModel
{
    private static readonly IBrush DefaultMarker = new ImmutableSolidColorBrush(Color.FromRgb(0x75, 0x75, 0x75));

    private readonly Func<AccountNodeViewModel, CancellationToken, Task<IReadOnlyList<MailFolder>>> _loadFolders;
    private readonly Func<AccountNodeViewModel, AccountViewSettings, Task> _changeView;
    private readonly Func<AccountNodeViewModel, Task> _openSettings;
    private bool _foldersRequested;
    private ImmutableSolidColorBrush? _fallbackMarker;

    public AccountNodeViewModel(
        AccountSettings settings,
        Func<AccountNodeViewModel, CancellationToken, Task<IReadOnlyList<MailFolder>>> loadFolders,
        Func<AccountNodeViewModel, AccountViewSettings, Task>? changeView = null,
        Func<AccountNodeViewModel, Task>? openSettings = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(loadFolders);
        Settings = settings;
        _loadFolders = loadFolders;
        _changeView = changeView ?? ((_, _) => Task.CompletedTask);
        _openSettings = openSettings ?? (_ => Task.CompletedTask);
        State = settings.IsEnabled ? AccountConnectionState.Unknown : AccountConnectionState.Disabled;
        ResetChildren();
    }

    /// <summary>The account's view settings with undefined (hand-edited) enum values replaced by the defaults.</summary>
    public AccountViewSettings View => Normalize(Settings.View);

    public bool IsFlat => View.FolderDisplay == FolderDisplayMode.Flat;

    public bool IsFolderTree => !IsFlat;

    public bool IsReadFilterAll => View.ReadFilter == ReadStateFilter.All;

    public bool IsReadFilterUnread => View.ReadFilter == ReadStateFilter.UnreadOnly;

    public bool IsReadFilterRead => View.ReadFilter == ReadStateFilter.ReadOnly;

    public bool IsFlaggedOnly => View.FlaggedOnly;

    /// <summary>POP3 has no folders and no flags: the folder and flag view options do not apply (the read filter does: the read state is kept locally).</summary>
    public bool SupportsFolderOptions => Settings.Protocol != MailProtocol.Pop3;

    public static AccountViewSettings Normalize(AccountViewSettings? view)
    {
        view ??= new AccountViewSettings();
        return view with
        {
            FolderDisplay = Enum.IsDefined(view.FolderDisplay) ? view.FolderDisplay : FolderDisplayMode.FolderTree,
            ReadFilter = Enum.IsDefined(view.ReadFilter) ? view.ReadFilter : ReadStateFilter.All,
        };
    }

    [RelayCommand]
    private Task SetFolderDisplay(FolderDisplayMode mode) => _changeView(this, View with { FolderDisplay = mode });

    [RelayCommand]
    private Task SetReadFilter(ReadStateFilter filter) => _changeView(this, View with { ReadFilter = filter });

    [RelayCommand]
    private Task ToggleFlaggedOnly() => _changeView(this, View with { FlaggedOnly = !View.FlaggedOnly });

    [RelayCommand]
    private Task OpenAccountSettings() => _openSettings(this);

    public AccountSettings Settings { get; private set; }

    public override AccountId? AccountId => Settings.Id;

    public override string Name => DisplayTextSanitizer.CleanSingleLine(Settings.DisplayName, 100);

    /// <summary>The account colour; an account without one shows its stable fallback colour (<see cref="SetFallbackColor"/>).</summary>
    public IBrush MarkerBrush => ParseColor(Settings.Color) ?? _fallbackMarker ?? DefaultMarker;

    /// <summary>Display-only colour for an account without a stored colour (<see cref="AccountColorPalette.Resolve"/>); never saved.</summary>
    public void SetFallbackColor(string? color)
    {
        var brush = ParseColor(color);
        if (Equals(brush?.Color, _fallbackMarker?.Color))
        {
            return;
        }

        _fallbackMarker = brush;
        OnPropertyChanged(nameof(MarkerBrush));
    }

    public bool IsReadOnly => Settings.AccessMode == AccessMode.ReadOnly;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(AutomationName), nameof(IsError), nameof(IsSynchronizing), nameof(IsPaused), nameof(IsIdle),
        nameof(StatusIconKey), nameof(HasStatusIcon))]
    public partial AccountConnectionState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(AutomationName))]
    public partial string? LastError { get; set; }

    /// <summary>The account is checked, but a folder selected for it does not exist on the server.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(AutomationName), nameof(StatusIconKey), nameof(HasStatusIcon))]
    public partial bool HasMissingFolders { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText), nameof(HasUnread))]
    public partial int UnreadCount { get; set; }

    public bool HasUnread => UnreadCount > 0;

    /// <summary>New (not yet seen) messages of the account.</summary>
    [ObservableProperty]
    public partial int NewCount { get; set; }

    /// <summary>Status icon next to the account: error, synchronizing or paused/disabled; none when idle.</summary>
    public string? StatusIconKey => State switch
    {
        AccountConnectionState.Error => IconKeys.Error,
        AccountConnectionState.Synchronizing => IconKeys.Sync,
        AccountConnectionState.Paused or AccountConnectionState.Disabled => IconKeys.Pause,
        _ when HasMissingFolders => IconKeys.Ambiguous,
        _ => null,
    };

    public bool HasStatusIcon => StatusIconKey is not null;

    public DateTimeOffset? LastSuccessUtc { get; set; }

    public bool IsError => State == AccountConnectionState.Error;

    public bool IsSynchronizing => State == AccountConnectionState.Synchronizing;

    public bool IsPaused => State is AccountConnectionState.Paused or AccountConnectionState.Disabled;

    public bool IsIdle => State == AccountConnectionState.Idle;

    public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>State plus "read-only"; used as tooltip and accessible name.</summary>
    public string StatusText
    {
        get
        {
            var text = DisplayFormat.ConnectionState(State);
            if (IsReadOnly)
            {
                text += " · " + Strings.AccessMode_ReadOnly;
            }

            // Only the localized category is shown; the untranslated server detail stays in diagnostics.
            if (State == AccountConnectionState.Error && !string.IsNullOrWhiteSpace(LastError))
            {
                text += " – " + DisplayFormat.AccountError(LastError);
            }
            else if (HasMissingFolders)
            {
                text += " – " + Strings.Status_MissingFolders;
            }

            return text;
        }
    }

    public string AutomationName => $"{Name}, {StatusText}";

    public void UpdateSettings(AccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var previous = Settings;
        Settings = settings;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(MarkerBrush));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AutomationName));
        OnPropertyChanged(nameof(View));
        OnPropertyChanged(nameof(IsFlat));
        OnPropertyChanged(nameof(IsFolderTree));
        OnPropertyChanged(nameof(IsReadFilterAll));
        OnPropertyChanged(nameof(IsReadFilterUnread));
        OnPropertyChanged(nameof(IsReadFilterRead));
        OnPropertyChanged(nameof(IsFlaggedOnly));
        OnPropertyChanged(nameof(SupportsFolderOptions));

        // The children depend on the display mode and on which folders are monitored.
        if (Normalize(previous.View).FolderDisplay != View.FolderDisplay
            || previous.MonitorAllFolders != settings.MonitorAllFolders
            || previous.AllFolders != settings.AllFolders
            || !previous.MonitoredFolders.SequenceEqual(settings.MonitoredFolders, StringComparer.Ordinal)
            || previous.Protocol != settings.Protocol
            || AccountConnectionPolicy.IsDifferentMailbox(previous, settings))
        {
            ResetChildren();
            if (IsExpanded && IsFolderTree)
            {
                _foldersRequested = true;
                FolderLoad = LoadFoldersAsync();
            }
        }
    }

    private void ResetChildren()
    {
        _foldersRequested = false;
        Children.Clear();
        if (IsFolderTree)
        {
            Children.Add(new PlaceholderNodeViewModel(Strings.Nav_LoadingFolders));
        }
        else
        {
            IsExpanded = false;
        }
    }

    /// <summary>The folder load triggered by expanding the node (for tests).</summary>
    public Task FolderLoad { get; private set; } = Task.CompletedTask;

    protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && !_foldersRequested && IsFolderTree)
        {
            _foldersRequested = true;
            FolderLoad = LoadFoldersAsync();
        }
    }

    private async Task LoadFoldersAsync()
    {
        IReadOnlyList<MailFolder> folders;
        try
        {
            folders = await _loadFolders(this, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The loader logs the cause; allow another attempt on the next expansion.
            _foldersRequested = false;
            Children.Clear();
            Children.Add(new PlaceholderNodeViewModel(Strings.Nav_FoldersUnavailable));
            return;
        }

        Children.Clear();
        if (IsFlat)
        {
            return;
        }

        var settings = Settings;
        var monitored = MonitoredFolderSelection.Select(settings, folders).Folders;
        foreach (var folder in monitored.OrderBy(f => f.Role == FolderRole.None ? 1 : 0).ThenBy(f => (int)f.Role))
        {
            Children.Add(new FolderNodeViewModel(Settings.Id, folder, MonitoredFolderSelection.ScopeId(settings, folder)));
        }

        if (Children.Count == 0)
        {
            Children.Add(new PlaceholderNodeViewModel(Strings.Nav_NoMonitoredFolders));
        }
    }

    private static ImmutableSolidColorBrush? ParseColor(string? color) =>
        AccountColorPalette.Normalize(color) is { } normalized && Color.TryParse(normalized, out var parsed) ? new ImmutableSolidColorBrush(parsed) : null;
}

/// <summary>A server folder or label of one account.</summary>
internal sealed class FolderNodeViewModel : NavigationNodeViewModel
{
    private readonly AccountId _accountId;
    private readonly string _scopeId;

    /// <param name="accountId">The account.</param>
    /// <param name="folder">The provider folder.</param>
    /// <param name="scopeId">Cache scope of the folder's messages (<see cref="MonitoredFolderSelection.ScopeId"/>); the folder ID when null.</param>
    public FolderNodeViewModel(AccountId accountId, MailFolder folder, string? scopeId = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _accountId = accountId;
        Folder = folder;
        _scopeId = scopeId ?? folder.Id;
    }

    public MailFolder Folder { get; }

    public override AccountId? AccountId => _accountId;

    /// <summary>The cache scope that holds this folder's messages (not always the provider folder ID: the inbox uses "inbox").</summary>
    public override string? FolderId => _scopeId;

    public override string Name => LabelFor(Folder);

    public string IconKey => IconFor(Folder.Role);

    /// <summary>Localized name of a well-known folder, otherwise the sanitized server name.</summary>
    public static string LabelFor(MailFolder folder) => folder.Role switch
    {
        FolderRole.Inbox => Strings.Folder_Inbox,
        FolderRole.Trash => Strings.Folder_Trash,
        FolderRole.Archive => Strings.Folder_Archive,
        FolderRole.Junk => Strings.Folder_Junk,
        FolderRole.Sent => Strings.Folder_Sent,
        FolderRole.Drafts => Strings.Folder_Drafts,
        _ => DisplayTextSanitizer.CleanSingleLine(folder.DisplayName, 100),
    };

    public static string IconFor(FolderRole role) => role switch
    {
        FolderRole.Inbox => IconKeys.Inbox,
        FolderRole.Trash => IconKeys.Trash,
        FolderRole.Archive => IconKeys.Archive,
        FolderRole.Junk => IconKeys.Junk,
        FolderRole.Sent => IconKeys.Sent,
        FolderRole.Drafts => IconKeys.Drafts,
        _ => IconKeys.Folder,
    };

    public bool HasUnread => Folder.UnreadCount is > 0;

    public string UnreadText => Folder.UnreadCount is > 0 and var count
        ? count.ToString(System.Globalization.CultureInfo.CurrentCulture)
        : string.Empty;
}

/// <summary>Non-selectable informational child ("Loading folders…").</summary>
internal sealed class PlaceholderNodeViewModel(string text) : NavigationNodeViewModel
{
    public override string Name { get; } = text;
}
