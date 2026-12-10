using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText))]
    public partial int UnreadCount { get; set; }

    public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;
}

/// <summary>An account with its status, unread count and lazily loaded folders.</summary>
internal sealed partial class AccountNodeViewModel : NavigationNodeViewModel
{
    private static readonly IBrush DefaultMarker = new ImmutableSolidColorBrush(Color.FromRgb(0x75, 0x75, 0x75));

    private readonly Func<AccountNodeViewModel, CancellationToken, Task<IReadOnlyList<MailFolder>>> _loadFolders;
    private bool _foldersRequested;

    public AccountNodeViewModel(
        AccountSettings settings,
        Func<AccountNodeViewModel, CancellationToken, Task<IReadOnlyList<MailFolder>>> loadFolders)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(loadFolders);
        Settings = settings;
        _loadFolders = loadFolders;
        State = settings.IsEnabled ? AccountConnectionState.Unknown : AccountConnectionState.Disabled;
        Children.Add(new PlaceholderNodeViewModel(Strings.Nav_LoadingFolders));
    }

    public AccountSettings Settings { get; private set; }

    public override AccountId? AccountId => Settings.Id;

    public override string Name => DisplayTextSanitizer.CleanSingleLine(Settings.DisplayName, 100);

    public IBrush MarkerBrush => ParseColor(Settings.Color);

    public bool IsReadOnly => Settings.AccessMode == AccessMode.ReadOnly;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(AutomationName), nameof(IsError), nameof(IsSynchronizing), nameof(IsPaused), nameof(IsIdle))]
    public partial AccountConnectionState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(AutomationName))]
    public partial string? LastError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnreadText))]
    public partial int UnreadCount { get; set; }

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

            return text;
        }
    }

    public string AutomationName => $"{Name}, {StatusText}";

    public void UpdateSettings(AccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(MarkerBrush));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AutomationName));
    }

    /// <summary>The folder load triggered by expanding the node (for tests).</summary>
    public Task FolderLoad { get; private set; } = Task.CompletedTask;

    protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && !_foldersRequested)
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
        foreach (var folder in folders.OrderBy(f => f.Role == FolderRole.None ? 1 : 0).ThenBy(f => (int)f.Role))
        {
            Children.Add(new FolderNodeViewModel(Settings.Id, folder));
        }
    }

    private static IBrush ParseColor(string? color) =>
        color is not null && Color.TryParse(color, out var parsed) ? new ImmutableSolidColorBrush(parsed) : DefaultMarker;
}

/// <summary>A server folder or label of one account.</summary>
internal sealed class FolderNodeViewModel : NavigationNodeViewModel
{
    private readonly AccountId _accountId;

    public FolderNodeViewModel(AccountId accountId, MailFolder folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _accountId = accountId;
        Folder = folder;
    }

    public MailFolder Folder { get; }

    public override AccountId? AccountId => _accountId;

    public override string? FolderId => Folder.Id;

    public override string Name => Folder.Role switch
    {
        FolderRole.Inbox => Strings.Folder_Inbox,
        FolderRole.Trash => Strings.Folder_Trash,
        FolderRole.Archive => Strings.Folder_Archive,
        FolderRole.Junk => Strings.Folder_Junk,
        FolderRole.Sent => Strings.Folder_Sent,
        FolderRole.Drafts => Strings.Folder_Drafts,
        _ => DisplayTextSanitizer.CleanSingleLine(Folder.DisplayName, 100),
    };

    public string UnreadText => Folder.UnreadCount is > 0 and var count
        ? count.ToString(System.Globalization.CultureInfo.CurrentCulture)
        : string.Empty;
}

/// <summary>Non-selectable informational child ("Loading folders…").</summary>
internal sealed class PlaceholderNodeViewModel(string text) : NavigationNodeViewModel
{
    public override string Name { get; } = text;
}
