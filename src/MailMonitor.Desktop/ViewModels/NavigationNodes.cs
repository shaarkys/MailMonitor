using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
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

    /// <summary>Background of the row or tab; the selection and pointer-over fills replace it.</summary>
    public virtual IBrush RowBackground => Brushes.Transparent;

    /// <summary>Space around the tree item (with its children).</summary>
    public virtual Thickness RowMargin => default;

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

    /// <summary>"Check now" of the context menu: every account.</summary>
    public System.Windows.Input.ICommand? CheckNowCommand { get; init; }

    [ObservableProperty]
    public partial bool IsGroupedByAccount { get; set; }

    [ObservableProperty]
    public partial bool IsGroupedByFolder { get; set; }

    public System.Windows.Input.ICommand? ToggleGroupByAccountCommand { get; init; }

    public System.Windows.Input.ICommand? ToggleGroupByFolderCommand { get; init; }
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
    private readonly Func<AccountNodeViewModel, Task> _checkNow;
    private readonly Func<AccountId, string, string, Task>? _excludeFolder;
    private bool _foldersRequested;
    private MessageListAppearance _appearance = MessageListAppearance.Default;
    private AccountColorBrushes? _tints;
    private ImmutableSolidColorBrush? _fallbackMarker;

    public AccountNodeViewModel(
        AccountSettings settings,
        Func<AccountNodeViewModel, CancellationToken, Task<IReadOnlyList<MailFolder>>> loadFolders,
        Func<AccountNodeViewModel, AccountViewSettings, Task>? changeView = null,
        Func<AccountNodeViewModel, Task>? openSettings = null,
        Func<AccountNodeViewModel, Task>? checkNow = null,
        Func<AccountId, string, string, Task>? excludeFolder = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(loadFolders);
        Settings = settings;
        _loadFolders = loadFolders;
        _changeView = changeView ?? ((_, _) => Task.CompletedTask);
        _openSettings = openSettings ?? (_ => Task.CompletedTask);
        _checkNow = checkNow ?? (_ => Task.CompletedTask);
        _excludeFolder = excludeFolder;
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

    public bool IsGroupedByFolder => SupportsFolderOptions && View.GroupByFolder;

    /// <summary>The whole-account list can hold messages of more than one folder.</summary>
    public bool MixesFolders => MonitoredFolderSelection.UsesAllFolders(Settings) || (SupportsFolderOptions && Settings.MonitoredFolders.Count > 1);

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
    private Task ToggleGroupByFolder() => _changeView(this, View with { GroupByFolder = !View.GroupByFolder });

    [RelayCommand]
    private Task OpenAccountSettings() => _openSettings(this);

    /// <summary>Checks this account now, also while automatic checking is paused; a disabled account cannot be checked.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private Task CheckNow() => _checkNow(this);

    public bool CanCheckNow => Settings.IsEnabled;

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
        OnPropertyChanged(nameof(RowBackground));
    }

    public override Thickness RowMargin => new(0, 6, 0, 0);

    /// <summary>A light band in the account colour, or none when account colours are turned off.</summary>
    public override IBrush RowBackground =>
        _tints is { } tints && _appearance.Style != MessageListAccountColorStyle.None && MarkerBrush is ISolidColorBrush marker
            ? tints.Tint(marker.Color, _appearance.IsDarkTheme)
            : Brushes.Transparent;

    public void ApplyAppearance(MessageListAppearance appearance, AccountColorBrushes brushes)
    {
        _appearance = appearance;
        _tints = brushes;
        OnPropertyChanged(nameof(RowBackground));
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
        OnPropertyChanged(nameof(RowBackground));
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
        OnPropertyChanged(nameof(IsGroupedByFolder));
        OnPropertyChanged(nameof(MixesFolders));
        CheckNowCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SupportsFolderOptions));

        // The children depend on the display mode and on which folders are monitored.
        if (Normalize(previous.View).FolderDisplay != View.FolderDisplay
            || previous.MonitorAllFolders != settings.MonitorAllFolders
            || previous.AllFolders != settings.AllFolders
            || !previous.MonitoredFolders.SequenceEqual(settings.MonitoredFolders, StringComparer.Ordinal)
            || !(previous.ExcludedFolders ?? []).SequenceEqual(settings.ExcludedFolders ?? [], StringComparer.Ordinal)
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
            Children.Add(new FolderNodeViewModel(
                Settings.Id,
                folder,
                MonitoredFolderSelection.ScopeId(settings, folder),
                _excludeFolder is not null && folder.Role != FolderRole.Inbox && MonitoredFolderSelection.CanExclude(settings, folder.Id) ? _excludeFolder : null,
                CheckNowCommand));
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
internal sealed partial class FolderNodeViewModel : NavigationNodeViewModel
{
    private readonly AccountId _accountId;
    private readonly string _scopeId;
    private readonly Func<AccountId, string, string, Task>? _exclude;

    /// <param name="accountId">The account.</param>
    /// <param name="folder">The provider folder.</param>
    /// <param name="scopeId">Cache scope of the folder's messages (<see cref="MonitoredFolderSelection.ScopeId"/>); the folder ID when null.</param>
    /// <param name="exclude">Excludes the folder from the account; null when that is not possible (inbox, only folder).</param>
    /// <param name="checkNow">Checks the account of the folder.</param>
    public FolderNodeViewModel(
        AccountId accountId,
        MailFolder folder,
        string? scopeId = null,
        Func<AccountId, string, string, Task>? exclude = null,
        System.Windows.Input.ICommand? checkNow = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _accountId = accountId;
        Folder = folder;
        _scopeId = scopeId ?? folder.Id;
        _exclude = exclude;
        CheckNowCommand = checkNow;
    }

    public MailFolder Folder { get; }

    public System.Windows.Input.ICommand? CheckNowCommand { get; }

    public bool CanExclude => _exclude is not null;

    [RelayCommand(CanExecute = nameof(CanExclude))]
    private Task Exclude() => _exclude?.Invoke(_accountId, Folder.Id, Name) ?? Task.CompletedTask;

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
