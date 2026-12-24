using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Notifications;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Rules;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Desktop.Views;
using MailMonitor.Security.Content;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Event data for a replaced message list: the keys that were selected before.</summary>
internal sealed class MessagesReplacedEventArgs(IReadOnlySet<MessageKey> previouslySelected) : EventArgs
{
    public IReadOnlySet<MessageKey> PreviouslySelected { get; } = previouslySelected;
}

/// <summary>How the user asked to open a message from the list.</summary>
internal enum MessageActivation
{
    /// <summary>A plain left click without modifier keys.</summary>
    Click = 0,

    /// <summary>A click with Ctrl or Shift (multi-selection); never opens a window.</summary>
    ModifiedClick = 1,

    DoubleClick = 2,

    /// <summary>The Enter key on the selected message.</summary>
    Keyboard = 3,
}

/// <summary>Effective read-state and flag filter of one account's messages in the current list.</summary>
internal readonly record struct ListFilter(ReadStateFilter Read, bool FlaggedOnly);

/// <summary>New and unread messages of one account (tray tooltip), in navigation order.</summary>
internal sealed record AccountMailCount(string Name, int New, int Unread);

/// <summary>
/// The main-window view state kept in settings.json (<see cref="UiPreferences"/>): the global "Unread only" filter, the
/// selected navigation node and the sort column. The search text is deliberately not part of it.
/// </summary>
internal sealed record MainViewState(bool UnreadOnly, NavigationSelection? Navigation, string? SortColumn, bool SortDescending)
{
    /// <summary>The state as stored; without a sort column the direction is irrelevant (the newest-first default).</summary>
    public static MainViewState Normalize(bool unreadOnly, NavigationSelection? navigation, string? sortColumn, bool sortDescending) =>
        new(unreadOnly, navigation is { AccountId: null } ? null : navigation, sortColumn, sortColumn is null || sortDescending);
}

/// <summary>
/// Main window state: navigation, message list (from the local cache), preview, commands and status
/// bar. Background events (sync, status, account changes) are marshalled to the UI thread.
/// </summary>
internal sealed partial class MainWindowViewModel : ObservableObject, IDisposable, IMessageWindowHost
{
    public const int MaxListedMessages = 5000;

    /// <summary>Upper bound of simultaneously open message windows.</summary>
    public const int MaxMessageWindows = 20;
    public const int MaxSearchLength = 200;

    /// <summary>Largest message saved as .eml.</summary>
    public const long MaxSaveBytes = 50L * 1024 * 1024;

    internal static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan ReloadDebounce = TimeSpan.FromMilliseconds(400);
    internal static readonly TimeSpan PreviewDebounce = TimeSpan.FromMilliseconds(200);

    /// <summary>How long a message must stay selected in the preview pane before it is marked read (Settings > Reading).</summary>
    internal static readonly TimeSpan MarkReadOnViewDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long the main window must stay active before its new messages count as seen.</summary>
    internal static readonly TimeSpan AcknowledgeNewDelay = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan CountsDebounce = TimeSpan.FromMilliseconds(150);

    /// <summary>Changes of the view state (filter, selected node, sort) are written to settings.json after this quiet period.</summary>
    internal static readonly TimeSpan ViewStateSaveDelay = TimeSpan.FromSeconds(1);

    private readonly AccountColorBrushes _accountBrushes = new();

    private readonly IAccountService _accounts;
    private readonly ISyncCoordinator _sync;
    private readonly FormattedViewOptions? _formattedView;
    private readonly IRemotePictureLoader? _pictureLoader;
    private readonly IMessageOperationService _operations;
    private readonly IMailProviderRegistry _providers;
    private readonly IMailboxCache _cache;
    private readonly ISecretStore _secretStore;
    private readonly ConfigurationUpdater _configuration;
    private readonly IDialogService _dialogs;
    private readonly IClipboardService _clipboard;
    private readonly IWindowNavigator _navigator;
    private readonly IAccountWizardLauncher _wizard;
    private readonly IImportLauncher? _importLauncher;
    private readonly IRuleProcessingService? _rules;
    private readonly UpdateMonitor? _updates;
    private readonly IUiDispatcher _dispatcher;
    private readonly IUserNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<MainWindowViewModel> _logger;
    private readonly Debouncer _searchDebouncer;
    private readonly Debouncer _reloadDebouncer;
    private readonly Debouncer _previewDebouncer;
    private readonly Debouncer _markReadDebouncer;
    private readonly Debouncer _acknowledgeDebouncer;
    private readonly Debouncer _countsDebouncer;
    private readonly Debouncer _viewStateDebouncer;
    private readonly AllAccountsNodeViewModel _allAccountsNode;
    private readonly SemaphoreSlim _accountsReloadGate = new(1, 1);
    private readonly SafeMessageReader _messageReader;
    private readonly IExternalLauncher _launcher;
    private readonly Dictionary<MessageKey, MessageWindowViewModel> _messageWindows = [];
    private readonly ConcurrentDictionary<AccountId, IReadOnlyDictionary<string, string>> _folderLabels = new();
    private readonly ConcurrentDictionary<AccountId, IReadOnlyDictionary<string, bool>> _foldersOutsideJunk = new();
    private readonly HashSet<AccountId> _folderLabelRequests = [];

    private volatile FrozenDictionary<AccountId, AccountSettings> _accountSnapshot = FrozenDictionary<AccountId, AccountSettings>.Empty;
    private volatile IReadOnlyList<MessageQuery> _currentQueries = [new() { Limit = MaxListedMessages }];
    private MessageWindowViewModel? _followWindow;
    private WindowPlacement? _messageWindowPlacement;
    private IReadOnlyList<MessageRowViewModel> _selection = [];
    private MessageSortField _sortField = MessageSortField.ReceivedUtc;
    private bool _sortDescending = true;
    private long _loadVersion;
    private bool _subscribed;
    private bool _initialized;
    private bool _disposed;
    private bool _accountsReloadQueued;
    private bool _isWindowActive;
    private bool _countsLoaded;
    private bool _acknowledgeOnFirstCounts;
    private MessageKey? _markReadCandidate;
    private string? _sortColumnId;
    private bool _sortColumnDescending = true;
    private volatile MainViewState? _savedViewState;
    private volatile MainViewState? _pendingViewState;
    private NavigationSelection? _pendingFolderRestore;

    public MainWindowViewModel(
        IAccountService accounts,
        ISyncCoordinator sync,
        IMessageOperationService operations,
        IMailProviderRegistry providers,
        IMailboxCache cache,
        ISecretStore secretStore,
        ConfigurationUpdater configuration,
        SafeMessageReader messageReader,
        IExternalLauncher launcher,
        IDialogService dialogs,
        IClipboardService clipboard,
        IWindowNavigator navigator,
        IAccountWizardLauncher wizard,
        IUiDispatcher dispatcher,
        IUserNotifier notifier,
        TimeProvider timeProvider,
        ILogger<MainWindowViewModel> logger,
        IImportLauncher? importLauncher = null,
        IRuleProcessingService? rules = null,
        UpdateMonitor? updates = null,
        FormattedViewOptions? formattedView = null,
        IRemotePictureLoader? pictureLoader = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(sync);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(messageReader);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(navigator);
        ArgumentNullException.ThrowIfNull(wizard);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _accounts = accounts;
        _sync = sync;
        _operations = operations;
        _providers = providers;
        _cache = cache;
        _secretStore = secretStore;
        _configuration = configuration;
        _dialogs = dialogs;
        _clipboard = clipboard;
        _navigator = navigator;
        _wizard = wizard;
        _dispatcher = dispatcher;
        _notifier = notifier;
        _time = timeProvider;
        _logger = logger;
        _messageReader = messageReader;
        _launcher = launcher;
        _importLauncher = importLauncher;
        _rules = rules;
        _updates = updates;
        _formattedView = formattedView;
        _pictureLoader = pictureLoader;
        UpdateText = string.Empty;
        if (_updates is not null)
        {
            _updates.Checked += OnUpdateChecked;
        }

        Preview = new PreviewViewModel(providers, messageReader, launcher, dialogs, timeProvider, logger, configuration, formattedView, pictureLoader, AllowsAutomaticPicturesAsync);
        _searchDebouncer = new Debouncer(timeProvider, SearchDebounce, ReloadMessagesAsync, OnBackgroundFailure);
        _reloadDebouncer = new Debouncer(timeProvider, ReloadDebounce, ReloadMessagesAsync, OnBackgroundFailure);
        _previewDebouncer = new Debouncer(timeProvider, PreviewDebounce, _ =>
        {
            _dispatcher.Post(ShowPreviewForSelection);
            return Task.CompletedTask;
        }, OnBackgroundFailure);
        _markReadDebouncer = new Debouncer(timeProvider, MarkReadOnViewDelay, _ =>
        {
            _dispatcher.Post(MarkSelectionReadAfterDelay);
            return Task.CompletedTask;
        }, OnBackgroundFailure);
        _acknowledgeDebouncer = new Debouncer(timeProvider, AcknowledgeNewDelay, AcknowledgeNewAsync, OnBackgroundFailure);
        _countsDebouncer = new Debouncer(timeProvider, CountsDebounce, RefreshCountsAsync, OnBackgroundFailure);
        _viewStateDebouncer = new Debouncer(timeProvider, ViewStateSaveDelay, SaveViewStateAsync, OnBackgroundFailure);

        _allAccountsNode = new AllAccountsNodeViewModel
        {
            CheckNowCommand = RefreshAllCommand,
            ToggleGroupByAccountCommand = ToggleGroupAllByAccountCommand,
            ToggleGroupByFolderCommand = ToggleGroupAllByFolderCommand,
        };
        Navigation.Add(_allAccountsNode);
        SelectedNode = _allAccountsNode;
        SearchText = string.Empty;
        StatusMessage = string.Empty;
        MonitoringStatusText = Strings.Status_Running;
        AccountErrorsText = string.Empty;
        LastSyncText = UiCulture.Format(Strings.Status_LastSync, Strings.Common_Never);
        MessageCountText = string.Empty;
        CacheInfoText = string.Empty;
        IsPreviewVisible = true;
        AreMessageActionsVisible = true;
    }

    /// <summary>Raised on the UI thread after the message list content was replaced.</summary>
    public event EventHandler<MessagesReplacedEventArgs>? MessagesReplaced;

    /// <summary>The view selects this listed message alone and scrolls to it (a click in the new-mail popup).</summary>
    public event EventHandler<MessageRowViewModel>? RevealRequested;

    /// <summary>An account was removed or switched to another mailbox: nothing may keep showing its messages. Raised on the UI thread.</summary>
    public event EventHandler<AccountId>? AccountContentRemoved;

    /// <summary>All new mail counts as seen (main window active, or "Mark all as seen"). Raised on the UI thread.</summary>
    public event EventHandler? NewMailAcknowledged;

    public ObservableCollection<NavigationNodeViewModel> Navigation { get; } = [];

    public RangeObservableCollection<MessageRowViewModel> Messages { get; } = [];

    public PreviewViewModel Preview { get; }

    public UiPreferences InitialUiPreferences { get; private set; } = new();

    public IReadOnlyList<MessageRowViewModel> Selection => _selection;

    /// <summary>The last message reload (for tests).</summary>
    public Task LastReload { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    public partial NavigationNodeViewModel? SelectedNode { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial bool UnreadOnly { get; set; }

    /// <summary>How messages open from the list (Settings > Reading).</summary>
    [ObservableProperty]
    public partial MessageOpenMode OpenMode { get; set; }

    /// <summary>How the account colour marks message rows (Settings > Appearance); applied to every row.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAccountStripe), nameof(ShowAccountEdge), nameof(ShowTabColorMarkers))]
    public partial MessageListAccountColorStyle AccountColorStyle { get; set; }

    /// <summary>The effective theme is dark (set by the view; row tints differ per theme).</summary>
    [ObservableProperty]
    public partial bool IsDarkTheme { get; set; }

    /// <summary>The Account column shows its colour bar (bar and tinted-row styles).</summary>
    public bool ShowAccountStripe => AccountColorStyle is MessageListAccountColorStyle.Stripe or MessageListAccountColorStyle.RowTint;

    /// <summary>Rows show a coloured left edge.</summary>
    public bool ShowAccountEdge => AccountColorStyle == MessageListAccountColorStyle.LeftBorder;

    /// <summary>The style and theme the rows are drawn with.</summary>
    internal MessageListAppearance Appearance => new(AccountColorStyle, IsDarkTheme);

    partial void OnAccountColorStyleChanged(MessageListAccountColorStyle value) => ApplyAppearanceToRows();

    partial void OnIsDarkThemeChanged(bool value) => ApplyAppearanceToRows();

    /// <summary>The message windows show the Delete command of the current mode (Trash or Mark).</summary>
    partial void OnDeleteModeChanged(DeleteMode value)
    {
        foreach (var window in _messageWindows.Values.Distinct())
        {
            window.Refresh();
        }
    }

    private void ApplyAppearanceToRows()
    {
        var appearance = Appearance;
        foreach (var row in Messages)
        {
            row.ApplyAppearance(appearance, _accountBrushes);
        }

        foreach (var node in Navigation.OfType<AccountNodeViewModel>())
        {
            node.ApplyAppearance(appearance, _accountBrushes);
        }
    }

    /// <summary>The selected node is an account shown flat: the list mixes folders and shows the Folder column.</summary>
    [ObservableProperty]
    public partial bool ShowFolderColumn { get; set; }

    /// <summary>The list is grouped by folder (view option of the selected account or of All accounts).</summary>
    [ObservableProperty]
    public partial bool GroupByFolder { get; private set; }

    /// <summary>The list is grouped by account (view option of All accounts).</summary>
    [ObservableProperty]
    public partial bool GroupByAccount { get; private set; }

    /// <summary>Open message windows (for tests and the shell).</summary>
    internal IReadOnlyCollection<MessageWindowViewModel> MessageWindows => [.. _messageWindows.Values.Distinct()];

    /// <summary>Supplies the rows in the order the list shows them (the grid may sort loaded rows); defaults to <see cref="Messages"/>.</summary>
    internal Func<IReadOnlyList<MessageRowViewModel>>? DisplayOrderProvider { get; set; }

    /// <summary>Last bounds of a message window, shared by all of them.</summary>
    internal WindowPlacement? MessageWindowPlacement => _messageWindowPlacement;

    [ObservableProperty]
    public partial bool IsPreviewVisible { get; set; }

    /// <summary>The bar with message commands above the preview (View menu).</summary>
    [ObservableProperty]
    public partial bool AreMessageActionsVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string StatusMessage { get; set; }

    public bool HasStatusMessage => StatusMessage.Length > 0;

    [ObservableProperty]
    public partial string MonitoringStatusText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePauseCommand))]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    public partial string AccountErrorsText { get; set; }

    [ObservableProperty]
    public partial bool HasAccountErrors { get; set; }

    [ObservableProperty]
    public partial string LastSyncText { get; set; }

    [ObservableProperty]
    public partial string MessageCountText { get; set; }

    [ObservableProperty]
    public partial string CacheInfoText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSecretStoreWarning))]
    public partial string? SecretStoreWarning { get; set; }

    public bool HasSecretStoreWarning => SecretStoreWarning is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAccounts), nameof(ShowNoMessages))]
    [NotifyCanExecuteChangedFor(nameof(RefreshSelectedCommand), nameof(RefreshAllCommand), nameof(TogglePauseCommand))]
    public partial bool HasNoAccounts { get; set; }

    public bool HasAccounts => !HasNoAccounts;

    /// <summary>True when the current list (after filters and search) is empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoMessages))]
    public partial bool IsMessageListEmpty { get; set; }

    /// <summary>Shows the "no messages" empty state over the message list (accounts exist, list is empty).</summary>
    public bool ShowNoMessages => HasAccounts && IsMessageListEmpty;

    [ObservableProperty]
    public partial int TotalUnread { get; set; }

    /// <summary>New (discovered after the initial synchronization, not yet seen) messages of every account.</summary>
    [ObservableProperty]
    public partial int TotalNew { get; set; }

    /// <summary>New and unread messages per account (tray tooltip); replaced after <see cref="TotalNew"/> and <see cref="TotalUnread"/>.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AccountMailCount> AccountCounts { get; private set; } = [];

    /// <summary>Which count the tray icon shows (Settings > Notifications).</summary>
    [ObservableProperty]
    public partial TrayCountMode TrayCountMode { get; set; } = TrayCountMode.New;

    /// <summary>When viewing marks a message read (Settings > Reading).</summary>
    public MarkReadOnViewMode MarkReadOnView { get; set; } = MarkReadOnViewMode.PreviewAndWindow;

    /// <summary>Viewing also marks the message read on the server where possible (Settings > Reading).</summary>
    public bool MarkReadOnServerOnView { get; set; }

    /// <summary>What the Delete command does (Settings > Deleting).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMarkMode), nameof(DeleteCommandText), nameof(DeleteButtonLabel), nameof(DeleteToolTip), nameof(ShowDeleteMarked))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    public partial DeleteMode DeleteMode { get; set; }

    /// <summary>The Delete command marks messages for deletion instead of moving them to the Trash.</summary>
    public bool IsMarkMode => DeleteMode == DeleteMode.MarkForDeletion;

    /// <summary>Ask before moving messages to the Trash (Settings > Deleting).</summary>
    public bool ConfirmMoveToTrash { get; set; } = true;

    /// <summary>Ask before deleting messages permanently (Settings > Deleting).</summary>
    public bool ConfirmPermanentDelete { get; set; } = true;

    /// <summary>Messages marked for deletion in every account (cache, survives restarts).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteMarkedText), nameof(MarkedCountText), nameof(HasMarked), nameof(ShowDeleteMarked))]
    [NotifyCanExecuteChangedFor(nameof(DeleteMarkedCommand), nameof(UnmarkAllCommand))]
    public partial int MarkedCount { get; set; }

    public bool HasMarked => MarkedCount > 0;

    /// <summary>The "Delete marked" toolbar button is shown while messages are marked or the Delete command marks.</summary>
    public bool ShowDeleteMarked => MarkedCount > 0 || IsMarkMode;

    /// <summary>"Delete marked (3)": toolbar, Message menu and tray menu.</summary>
    public string DeleteMarkedText => UiCulture.Format(Strings.Command_DeleteMarked, MarkedCount);

    /// <summary>Status bar: "3 marked for deletion".</summary>
    public string MarkedCountText => MarkedCount > 0 ? UiCulture.FormatCount(nameof(Strings.Status_Marked_One)[..^4], MarkedCount) : string.Empty;

    /// <summary>Menu text of the Delete command in the current mode.</summary>
    public string DeleteCommandText => IsMarkMode ? Strings.Command_ToggleMarkForDeletion : Strings.Command_MoveToTrash;

    /// <summary>Short label of the toolbar Trash button: "Mark" in mark-for-deletion mode.</summary>
    public string DeleteButtonLabel => IsMarkMode ? Strings.Toolbar_MarkForDeletion : Strings.Toolbar_Trash;

    /// <summary>Tooltip of the toolbar Trash button: what a click does now, and that Shift deletes permanently.</summary>
    public string DeleteToolTip
    {
        get
        {
            var tip = IsMarkMode ? Strings.Tip_MarkForDeletion : MoveToTrashToolTip;
            return tip + Environment.NewLine + Strings.Tip_ShiftDeletesPermanently;
        }
    }

    /// <summary>The last scheduled save of the view state (for tests).</summary>
    internal Task PendingViewStateSave => _viewStateDebouncer.LastRun;

    /// <summary>The last restore of a saved folder selection (for tests).</summary>
    internal Task FolderRestore { get; private set; } = Task.CompletedTask;

    /// <summary>The last mark-read-on-view action (for tests).</summary>
    internal Task LastViewedMark { get; private set; } = Task.CompletedTask;

    /// <summary>The last scheduled preview mark-read run (for tests).</summary>
    internal Task PendingMarkReadRun => _markReadDebouncer.LastRun;

    /// <summary>The last scheduled acknowledgement of new messages (for tests).</summary>
    internal Task PendingAcknowledgeRun => _acknowledgeDebouncer.LastRun;

    /// <summary>The last scheduled count refresh (for tests).</summary>
    internal Task PendingCountsRun => _countsDebouncer.LastRun;

    public string PauseMenuText => IsPaused ? Strings.Command_Resume : Strings.Command_Pause;

    /// <summary>Short pause/resume label of the command bar (no access key).</summary>
    public string PauseToolbarText => IsPaused ? Strings.Toolbar_Resume : Strings.Toolbar_Pause;

    public string MarkReadToolTip => Describe(MessageOperationKind.MarkRead, Strings.Tip_MarkRead);

    public string MarkUnreadToolTip => Describe(MessageOperationKind.MarkUnread, Strings.Tip_MarkUnread);

    public string FlagToolTip => Describe(MessageOperationKind.Flag, Strings.Tip_Flag);

    public string MoveToTrashToolTip => Describe(MessageOperationKind.MoveToTrash, Strings.Tip_MoveToTrash);

    /// <summary>
    /// "Delete permanently" exists only while every selected message belongs to an account in manage mode whose provider
    /// supports irreversible deletion; otherwise the command is hidden, not merely disabled.
    /// </summary>
    public bool IsDeletePermanentlyAvailable => GetAvailability(MessageOperationKind.DeletePermanently).IsAllowed;

    public string SaveAsEmlToolTip => SingleSelectionReason(requireRawMime: true) ?? Strings.Tip_SaveAsEml;

    public string ViewHeadersToolTip => SingleSelectionReason(requireRawMime: false) ?? Strings.Tip_ViewHeaders;

    /// <summary>Loads accounts, statuses, preferences and the first page of messages; subscribes to events.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(true);
        InitialUiPreferences = configuration.Ui;
        IsPreviewVisible = configuration.Ui.PreviewPaneVisible;
        AreMessageActionsVisible = configuration.Ui.MessageActionsVisible;
        IsPaused = _sync.IsPaused;
        OpenMode = NormalizeOpenMode(configuration.General.MessageOpenMode);
        AccountColorStyle = MessageListAppearance.Normalize(configuration.General.AccountColorStyle);
        ApplyReadingSettings(configuration.General);
        ApplyDeleteSettings(configuration.General);
        ApplyNavigationSettings(configuration.General);
        ApplyAllAccountsGrouping(configuration.General.GroupAllAccountsByAccount, configuration.General.GroupAllAccountsByFolder);
        _messageWindowPlacement = configuration.Ui.MessageWindow;

        if (!_subscribed)
        {
            _accounts.AccountsChanged += OnAccountsChanged;
            _sync.StatusChanged += OnStatusChanged;
            _sync.SyncCompleted += OnSyncCompleted;
            _configuration.GeneralSettingsSaved += OnGeneralSettingsSaved;
            if (_rules is not null)
            {
                _rules.AnnotationsChanged += OnAnnotationsChanged;
            }

            _subscribed = true;
        }

        await ReloadAccountsAsync(cancellationToken).ConfigureAwait(true);
        await CheckSecretStoreAsync(cancellationToken).ConfigureAwait(true);
        RestoreViewState(configuration.Ui);
        _initialized = true;
        UpdateQuery();
        LastReload = ReloadMessagesAsync(cancellationToken);
        await LastReload.ConfigureAwait(true);
    }

    /// <summary>Called by the view whenever the grid selection changes.</summary>
    public void SetSelection(IReadOnlyList<MessageRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _selection = [.. rows];
        NotifySelectionDependents();
        if (IsPreviewVisible)
        {
            _previewDebouncer.Trigger();
        }

        ScheduleMarkReadOnView();
    }

    /// <summary>
    /// Called by the view when the main window is activated or deactivated. After it stayed active for
    /// <see cref="AcknowledgeNewDelay"/>, every new message counts as seen (PopMan: opening the window acknowledges new mail).
    /// If the window is activated before the counts were first loaded (at startup), the first count load
    /// schedules the acknowledgement instead, so new flags kept from the previous session are cleared too.
    /// Mail that arrives later while the window stays active stays new until the next activation.
    /// </summary>
    public void SetWindowActive(bool active)
    {
        _isWindowActive = active;
        _acknowledgeOnFirstCounts = active && !_countsLoaded;
        if (active && TotalNew > 0)
        {
            _acknowledgeDebouncer.Trigger();
        }
        else if (!active)
        {
            _acknowledgeDebouncer.Cancel();
        }
    }

    public Task SaveUiPreferencesAsync(UiPreferences preferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var placement = _messageWindowPlacement;
        var unreadOnly = UnreadOnly;
        var navigation = CurrentNavigationSelection();

        // The layout save includes the view state; a pending debounced save would only repeat it.
        _viewStateDebouncer.Cancel();
        return _configuration.UpdateUiAsync(
            current => preferences with
            {
                PreviewPaneVisible = IsPreviewVisible,
                MessageActionsVisible = AreMessageActionsVisible,
                MessageWindow = placement ?? current.MessageWindow,
                UnreadOnly = unreadOnly,
                SelectedNavigation = navigation,
            },
            cancellationToken);
    }

    // ----- View state (settings.json) -----------------------------------------------------------

    /// <summary>The selected navigation node as stored (a folder restore that is still running counts as its target).</summary>
    internal NavigationSelection? CurrentNavigationSelection() => _pendingFolderRestore ?? (SelectedNode switch
    {
        AccountNodeViewModel account => new NavigationSelection { AccountId = account.Settings.Id },
        FolderNodeViewModel folder => new NavigationSelection { AccountId = folder.AccountId, FolderId = folder.FolderId },
        _ => null,
    });

    private MainViewState CurrentViewState() =>
        MainViewState.Normalize(UnreadOnly, CurrentNavigationSelection(), _sortColumnId, _sortColumnDescending);

    /// <summary>
    /// Applies the saved view state before the first query: the "Unread only" filter and the selected node. A node that no
    /// longer exists falls back to All accounts (account removed) or to its account (folder no longer monitored or shown).
    /// A folder needs the account's folder list, which is loaded in the background; the account is shown meanwhile.
    /// </summary>
    private void RestoreViewState(UiPreferences ui)
    {
        _savedViewState = MainViewState.Normalize(ui.UnreadOnly, ui.SelectedNavigation, ui.SortColumn, ui.SortDescending);
        _sortColumnId = ui.SortColumn;
        _sortColumnDescending = ui.SortDescending;
        UnreadOnly = ui.UnreadOnly;
        if (ui.SelectedNavigation is not { AccountId: { } accountId } selection
            || Navigation.OfType<AccountNodeViewModel>().FirstOrDefault(n => n.Settings.Id == accountId) is not { } node)
        {
            SelectedNode = _allAccountsNode;
            return;
        }

        SelectedNode = node;
        if (selection.FolderId is { Length: > 0 } folderId && node.IsFolderTree)
        {
            _pendingFolderRestore = selection;
            FolderRestore = RestoreFolderAsync(node, selection, folderId);
        }
    }

    private async Task RestoreFolderAsync(AccountNodeViewModel node, NavigationSelection selection, string folderId)
    {
        try
        {
            node.IsExpanded = true;
            await node.FolderLoad.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // LoadFoldersAsync logs its own failures; the account stays selected.
            MainLog.BackgroundFailure(_logger, ex.GetType().Name);
        }

        if (!ReferenceEquals(_pendingFolderRestore, selection) || _disposed)
        {
            return;
        }

        // The user did not choose another node meanwhile.
        _pendingFolderRestore = null;
        if (ReferenceEquals(SelectedNode, node)
            && node.Children.OfType<FolderNodeViewModel>().FirstOrDefault(f => string.Equals(f.FolderId, folderId, StringComparison.Ordinal)) is { } folder)
        {
            SelectedNode = folder;
        }
        else
        {
            ScheduleViewStateSave();
        }
    }

    /// <summary>Saves the view state after <see cref="ViewStateSaveDelay"/> when it differs from the stored one.</summary>
    private void ScheduleViewStateSave()
    {
        if (!_initialized || _disposed || _pendingFolderRestore is not null)
        {
            return;
        }

        var state = CurrentViewState();
        if (state == _savedViewState)
        {
            _pendingViewState = null;
            _viewStateDebouncer.Cancel();
            return;
        }

        _pendingViewState = state;
        _viewStateDebouncer.Trigger();
    }

    private async Task SaveViewStateAsync(CancellationToken cancellationToken)
    {
        if (_pendingViewState is not { } state)
        {
            return;
        }

        try
        {
            await _configuration.UpdateUiAsync(
                    ui => ui with
                    {
                        UnreadOnly = state.UnreadOnly,
                        SelectedNavigation = state.Navigation,
                        SortColumn = state.SortColumn,
                        SortDescending = state.SortDescending,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            _savedViewState = state;
            MainLog.ViewStateSaved(_logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            MainLog.ViewStateSaveFailed(_logger, ex.GetType().Name);
        }
    }

    public AccountSettings? FindAccount(AccountId accountId) =>
        _accountSnapshot.TryGetValue(accountId, out var account) ? account : null;

    internal OperationAvailability GetAvailability(MessageOperationKind kind) =>
        GetAvailability(kind, [.. _selection.Select(r => r.Key)]);

    public OperationAvailability GetAvailability(MessageOperationKind kind, IReadOnlyList<MessageKey> keys) =>
        OperationPlanner.Evaluate(keys, kind, FindAccount, CapabilitiesOf);

    /// <summary>Shows the preview of the single selected message (or clears it).</summary>
    internal void ShowPreviewForSelection()
    {
        if (!IsPreviewVisible)
        {
            return;
        }

        if (_selection.Count != 1)
        {
            Preview.Clear(_selection.Count > 1 ? Strings.Preview_MultipleSelected : null);
            return;
        }

        var row = _selection[0];
        if (FindAccount(row.Key.AccountId) is not { } account)
        {
            Preview.Clear();
            return;
        }

        _ = Preview.ShowAsync(row, account);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_updates is not null)
        {
            _updates.Checked -= OnUpdateChecked;
        }

        if (_subscribed)
        {
            _accounts.AccountsChanged -= OnAccountsChanged;
            _sync.StatusChanged -= OnStatusChanged;
            _sync.SyncCompleted -= OnSyncCompleted;
            _configuration.GeneralSettingsSaved -= OnGeneralSettingsSaved;
            if (_rules is not null)
            {
                _rules.AnnotationsChanged -= OnAnnotationsChanged;
            }
        }

        foreach (var window in _messageWindows.Values.Distinct().ToList())
        {
            window.Dispose();
        }

        _messageWindows.Clear();
        DetachTabAccount();
        _searchDebouncer.Dispose();
        _reloadDebouncer.Dispose();
        _previewDebouncer.Dispose();
        _markReadDebouncer.Dispose();
        _acknowledgeDebouncer.Dispose();
        _countsDebouncer.Dispose();
        _viewStateDebouncer.Dispose();
        Preview.Dispose();
    }

    partial void OnSelectedNodeChanged(NavigationNodeViewModel? oldValue, NavigationNodeViewModel? newValue)
    {
        if (newValue is PlaceholderNodeViewModel)
        {
            // Informational rows are not filters; keep the previous selection.
            SelectedNode = oldValue;
            return;
        }

        // A node chosen by the user (or a fallback) replaces a folder selection that is still being restored.
        _pendingFolderRestore = null;
        SyncTabsToSelection();
        UpdateQuery();
        if (_initialized)
        {
            _reloadDebouncer.Cancel();
            LastReload = ReloadMessagesAsync(CancellationToken.None);
        }

        ScheduleViewStateSave();
    }

    partial void OnSearchTextChanged(string value)
    {
        UpdateQuery();
        if (_initialized)
        {
            _searchDebouncer.Trigger();
        }
    }

    partial void OnUnreadOnlyChanged(bool value)
    {
        UpdateQuery();
        if (_initialized)
        {
            LastReload = ReloadMessagesAsync(CancellationToken.None);
        }

        ScheduleViewStateSave();
    }

    partial void OnIsPreviewVisibleChanged(bool value)
    {
        if (value)
        {
            ShowPreviewForSelection();
        }
        else
        {
            Preview.Clear();
        }
    }

    partial void OnHasNoAccountsChanged(bool value) => UpdateMonitoringStatus();

    /// <summary>Without accounts nothing is monitored, so the status bar must not claim that monitoring runs.</summary>
    private void UpdateMonitoringStatus() =>
        MonitoringStatusText = HasNoAccounts ? Strings.Status_NoAccounts : IsPaused ? Strings.Status_Paused : Strings.Status_Running;

    partial void OnIsPausedChanged(bool value)
    {
        UpdateMonitoringStatus();
        OnPropertyChanged(nameof(PauseMenuText));
        OnPropertyChanged(nameof(PauseToolbarText));
    }

    private void UpdateQuery()
    {
        var search = SearchText?.Trim() ?? string.Empty;
        if (search.Length > MaxSearchLength)
        {
            search = search[..MaxSearchLength];
        }

        var node = SelectedNode ?? _allAccountsNode;
        _currentQueries = BuildQueries(node, _accountSnapshot, search.Length == 0 ? null : search, UnreadOnly, _sortField, _sortDescending);
        ApplyFolderView();
    }

    /// <summary>
    /// How folders are told apart while a whole account is listed: by group headers, or by the Folder column when the list
    /// mixes folders (always in a flat account; in the tabs layout there is no folder tree next to the list).
    /// </summary>
    private void ApplyFolderView()
    {
        var account = SelectedNode as AccountNodeViewModel;
        var all = SelectedNode is null or AllAccountsNodeViewModel;
        GroupByAccount = all && _allAccountsNode.IsGroupedByAccount;
        GroupByFolder = all ? _allAccountsNode.IsGroupedByFolder : account is { IsGroupedByFolder: true };
        ShowFolderColumn = !GroupByFolder && account is not null && (account.IsFlat || (IsTabsLayout && account.MixesFolders));
        if ((ShowFolderColumn || GroupByFolder) && _initialized && account is not null)
        {
            _ = EnsureFolderLabelsAsync(account);
        }

        if (all && GroupByFolder && _initialized)
        {
            foreach (var node in Navigation.OfType<AccountNodeViewModel>().Where(n => n.SupportsFolderOptions && n.Settings.IsEnabled))
            {
                _ = EnsureFolderLabelsAsync(node);
            }
        }
    }

    [RelayCommand]
    private Task ToggleGroupAllByAccountAsync() =>
        ChangeAllAccountsGroupingAsync(!_allAccountsNode.IsGroupedByAccount, _allAccountsNode.IsGroupedByFolder);

    [RelayCommand]
    private Task ToggleGroupAllByFolderAsync() =>
        ChangeAllAccountsGroupingAsync(_allAccountsNode.IsGroupedByAccount, !_allAccountsNode.IsGroupedByFolder);

    private async Task ChangeAllAccountsGroupingAsync(bool byAccount, bool byFolder)
    {
        ApplyAllAccountsGrouping(byAccount, byFolder);
        try
        {
            await _configuration.UpdateGeneralAsync(
                g => g with { GroupAllAccountsByAccount = byAccount, GroupAllAccountsByFolder = byFolder }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.NavigationLayoutSaveFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Status_LayoutSaveFailed;
        }
    }

    private void ApplyAllAccountsGrouping(bool byAccount, bool byFolder)
    {
        _allAccountsNode.IsGroupedByAccount = byAccount;
        _allAccountsNode.IsGroupedByFolder = byFolder;
        ApplyFolderView();
    }

    /// <summary>
    /// The read-state and flag filter of one account: the global "Unread only" toggle overrides the account's read filter
    /// for the current view; the account's "flagged only" still applies. The read filters use the effective read state, which
    /// POP3 accounts keep locally, so they apply to every protocol.
    /// </summary>
    internal static ListFilter EffectiveFilter(AccountSettings? account, bool unreadOnly)
    {
        var view = AccountNodeViewModel.Normalize(account?.View);
        var read = unreadOnly ? ReadStateFilter.UnreadOnly : view.ReadFilter;
        return new ListFilter(read, view.FlaggedOnly);
    }

    /// <summary>
    /// Cache queries of the current list. A single account (or one of its folders) is one query with that account's
    /// filter. "All accounts" is one query when every account uses the same filter, otherwise one query per group of
    /// accounts with equal filters; their results are merged in the same order (<see cref="CompareMessages"/>).
    /// </summary>
    internal static IReadOnlyList<MessageQuery> BuildQueries(
        NavigationNodeViewModel node,
        IReadOnlyDictionary<AccountId, AccountSettings> accounts,
        string? search,
        bool unreadOnly,
        MessageSortField sortField,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(accounts);
        var template = new MessageQuery
        {
            FolderId = node.FolderId,
            SearchText = search,
            SortBy = sortField,
            Descending = descending,
            Limit = MaxListedMessages,
        };

        if (node.AccountId is { } accountId)
        {
            return [WithFilter(template with { Accounts = [accountId] }, EffectiveFilter(accounts.GetValueOrDefault(accountId), unreadOnly))];
        }

        var groups = accounts.Values
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Id.ToString(), StringComparer.Ordinal)
            .GroupBy(a => EffectiveFilter(a, unreadOnly))
            .ToList();
        if (groups.Count <= 1)
        {
            return [WithFilter(template, groups.Count == 1 ? groups[0].Key : EffectiveFilter(null, unreadOnly))];
        }

        return [.. groups.Select(g => WithFilter(template with { Accounts = [.. g.Select(a => a.Id)] }, g.Key))];
    }

    private static MessageQuery WithFilter(MessageQuery query, ListFilter filter) => query with
    {
        UnreadOnly = filter.Read == ReadStateFilter.UnreadOnly,
        ReadMessagesOnly = filter.Read == ReadStateFilter.ReadOnly,
        FlaggedOnly = filter.FlaggedOnly,
    };

    /// <summary>Order of merged query results; mirrors the cache's ORDER BY, with the message key as a stable tie-breaker.</summary>
    internal static int CompareMessages(CachedMessage x, CachedMessage y, MessageSortField field, bool descending)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);
        var a = x.Summary;
        var b = y.Summary;
        var result = field switch
        {
            MessageSortField.Sender => string.Compare(a.From?.Address, b.From?.Address, StringComparison.OrdinalIgnoreCase),
            MessageSortField.Subject => string.Compare(a.Subject, b.Subject, StringComparison.OrdinalIgnoreCase),
            MessageSortField.Size => Nullable.Compare(a.SizeBytes, b.SizeBytes),
            MessageSortField.Account => string.CompareOrdinal(a.Key.AccountId.ToString(), b.Key.AccountId.ToString()),
            _ => a.ReceivedUtc.CompareTo(b.ReceivedUtc),
        };
        if (descending)
        {
            result = -result;
        }

        return result != 0 ? result : string.CompareOrdinal(a.Key.ToString(), b.Key.ToString());
    }

    private static MessageOpenMode NormalizeOpenMode(MessageOpenMode mode) =>
        Enum.IsDefined(mode) ? mode : MessageOpenMode.DoubleClickOpensWindow;

    private void OnGeneralSettingsSaved(object? sender, GeneralSettings saved) =>
        _dispatcher.Post(() =>
        {
            OpenMode = NormalizeOpenMode(saved.MessageOpenMode);
            AccountColorStyle = MessageListAppearance.Normalize(saved.AccountColorStyle);
            ApplyReadingSettings(saved);
            ApplyDeleteSettings(saved);
            ApplyNavigationSettings(saved);
            ApplyAllAccountsGrouping(saved.GroupAllAccountsByAccount, saved.GroupAllAccountsByFolder);
            Preview.ApplyShowFormatted(saved.ShowFormattedMessages);
            Preview.ApplyLoadRemotePictures(saved.LoadRemotePictures);
            foreach (var window in MessageWindows)
            {
                window.Preview.ApplyShowFormatted(saved.ShowFormattedMessages);
                window.Preview.ApplyLoadRemotePictures(saved.LoadRemotePictures);
            }
        });

    private void ApplyReadingSettings(GeneralSettings general)
    {
        MarkReadOnView = Enum.IsDefined(general.MarkReadOnView) ? general.MarkReadOnView : MarkReadOnViewMode.PreviewAndWindow;
        MarkReadOnServerOnView = general.MarkReadOnServerOnView;
        TrayCountMode = Enum.IsDefined(general.TrayCountMode) ? general.TrayCountMode : TrayCountMode.New;
    }

    private void ApplyDeleteSettings(GeneralSettings general)
    {
        DeleteMode = Enum.IsDefined(general.DeleteMode) ? general.DeleteMode : DeleteMode.Immediate;
        ConfirmMoveToTrash = general.ConfirmMoveToTrash;
        ConfirmPermanentDelete = general.ConfirmPermanentDelete;
    }

    /// <summary>
    /// Maps a grid column identifier to the cache sort field whose order it displays, or null when the
    /// column has no cache equivalent (those columns are ordered in the grid, within the loaded rows).
    /// </summary>
    internal static MessageSortField? SortFieldForColumn(string? columnId) => columnId switch
    {
        "Received" => MessageSortField.ReceivedUtc,
        "Subject" => MessageSortField.Subject,
        "SenderAddress" => MessageSortField.Sender,
        "Size" => MessageSortField.Size,
        _ => null,
    };

    /// <summary>
    /// Applies the grid's sort column to the cache query, so the loaded rows (at most
    /// <see cref="MaxListedMessages"/>) are the first ones in that order across the whole cache, not
    /// only a re-ordering of the newest rows. Columns without a cache sort field keep the newest-first
    /// query and are ordered by the grid within the loaded rows.
    /// </summary>
    public void SetSort(string? columnId, bool descending)
    {
        _sortColumnId = columnId;
        _sortColumnDescending = descending;
        ScheduleViewStateSave();
        var field = SortFieldForColumn(columnId);
        var (sortField, sortDescending) = field is { } mapped ? (mapped, descending) : (MessageSortField.ReceivedUtc, true);
        if (sortField == _sortField && sortDescending == _sortDescending)
        {
            return;
        }

        _sortField = sortField;
        _sortDescending = sortDescending;
        UpdateQuery();
        if (_initialized)
        {
            _reloadDebouncer.Cancel();
            LastReload = ReloadMessagesAsync(CancellationToken.None);
        }
    }

    private string Describe(MessageOperationKind kind, string defaultTip) => GetAvailability(kind).Describe(defaultTip);

    private string? SingleSelectionReason(bool requireRawMime) =>
        _selection.Count != 1 ? Strings.Reason_SingleSelection : SingleMessageReason(_selection[0].Key, requireRawMime);

    public string? SingleMessageReason(MessageKey key, bool requireRawMime)
    {
        if (FindAccount(key.AccountId) is not { } account)
        {
            return Strings.Reason_AccountMissing;
        }

        if (requireRawMime && (CapabilitiesOf(account) & ProviderCapabilities.RawMime) == 0)
        {
            return UiCulture.Format(Strings.Reason_CapabilityMissing, DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100));
        }

        return null;
    }

    private ProviderCapabilities CapabilitiesOf(AccountSettings account)
    {
        try
        {
            using var lease = _providers.AcquireProvider(account);
            return lease.Provider.Capabilities;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or MailProviderException or ObjectDisposedException)
        {
            MainLog.ProviderUnavailable(_logger, account.Id, ex.GetType().Name);
            return ProviderCapabilities.None;
        }
    }

    private void NotifySelectionDependents()
    {
        MarkReadCommand.NotifyCanExecuteChanged();
        MarkUnreadCommand.NotifyCanExecuteChanged();
        ToggleFlagCommand.NotifyCanExecuteChanged();
        MoveToTrashCommand.NotifyCanExecuteChanged();
        DeletePermanentlyCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        DeletePermanentlyNowCommand.NotifyCanExecuteChanged();
        ViewHeadersCommand.NotifyCanExecuteChanged();
        SaveAsEmlCommand.NotifyCanExecuteChanged();
        CopySenderCommand.NotifyCanExecuteChanged();
        CopySubjectCommand.NotifyCanExecuteChanged();
        OpenSelectedInWindowCommand.NotifyCanExecuteChanged();
        CreateRuleFromMessageCommand.NotifyCanExecuteChanged();
        ExcludeSelectedFolderCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExcludeSelectedFolder));
        OnPropertyChanged(nameof(ExcludeSelectedFolderText));
        OnPropertyChanged(nameof(MarkReadToolTip));
        OnPropertyChanged(nameof(MarkUnreadToolTip));
        OnPropertyChanged(nameof(FlagToolTip));
        OnPropertyChanged(nameof(MoveToTrashToolTip));
        OnPropertyChanged(nameof(DeleteToolTip));
        OnPropertyChanged(nameof(IsDeletePermanentlyAvailable));
        OnPropertyChanged(nameof(SaveAsEmlToolTip));
        OnPropertyChanged(nameof(ViewHeadersToolTip));
    }

    // ----- Loading ---------------------------------------------------------------------------

    private async Task ReloadAccountsAsync(CancellationToken cancellationToken)
    {
        // Reloads are serialized: each one reads the account list and then rebuilds the navigation from it, so two
        // overlapping reloads must not interleave (that inserted duplicate nodes and applied stale lists).
        await _accountsReloadGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            await ReloadAccountsCoreAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _accountsReloadGate.Release();
        }
    }

    private async Task ReloadAccountsCoreAsync(CancellationToken cancellationToken)
    {
        var accounts = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(true);
        var known = Navigation.OfType<AccountNodeViewModel>().Select(n => n.Settings.Id).ToHashSet();
        var added = accounts.Where(a => !known.Contains(a.Id)).Select(a => a.Id).ToList();

        // All awaits happen before the navigation is touched; the mutation below runs without interruption.
        // SQLite calls complete synchronously; keep them off the UI thread.
        var statuses = added.Count == 0
            ? new Dictionary<AccountId, AccountRuntimeStatus?>()
            : await Task.Run(() => LoadStatusesAsync(added, cancellationToken), cancellationToken).ConfigureAwait(true);

        var switched = accounts
            .Where(a => _accountSnapshot.TryGetValue(a.Id, out var previous) && AccountConnectionPolicy.IsDifferentMailbox(previous, a))
            .Select(a => a.Id)
            .ToHashSet();
        foreach (var accountId in switched)
        {
            _folderLabels.TryRemove(accountId, out _);
            _foldersOutsideJunk.TryRemove(accountId, out _);
            _folderLabelRequests.Remove(accountId);
        }

        var gone = _accountSnapshot.Keys.Except(accounts.Select(a => a.Id)).Concat(switched).ToList();
        _accountSnapshot = accounts.ToFrozenDictionary(a => a.Id);
        HasNoAccounts = accounts.Count == 0;

        var existing = Navigation.OfType<AccountNodeViewModel>().ToDictionary(n => n.Settings.Id);
        foreach (var removed in existing.Values.Where(n => !_accountSnapshot.ContainsKey(n.Settings.Id)).ToList())
        {
            Navigation.Remove(removed);
            if (ReferenceEquals(SelectedNode, removed) || SelectedNode?.AccountId == removed.Settings.Id)
            {
                SelectedNode = _allAccountsNode;
            }
        }

        var colors = AccountColorPalette.ResolveAccounts(accounts);
        var position = 1;
        foreach (var account in accounts)
        {
            if (existing.TryGetValue(account.Id, out var node))
            {
                node.UpdateSettings(account);
                KeepSelectionValid(node);
                var current = Navigation.IndexOf(node);
                if (current != position)
                {
                    Navigation.Move(current, position);
                }
            }
            else
            {
                node = new AccountNodeViewModel(
                    account, LoadFoldersAsync, ChangeAccountViewAsync, OpenAccountSettingsAsync, n => RefreshCoreAsync(n.Settings.Id), ExcludeFolderAsync);
                Navigation.Insert(position, node);
                if (statuses.GetValueOrDefault(account.Id) is { } status)
                {
                    ApplyStatus(node, status);
                }
                else if (!account.IsEnabled)
                {
                    node.State = AccountConnectionState.Disabled;
                }
            }

            node.SetFallbackColor(colors.GetValueOrDefault(account.Id));
            node.ApplyAppearance(Appearance, _accountBrushes);
            position++;
        }

        UpdateAccountSummary();
        NotifySelectionDependents();
        ApplyFolderView();
        CloseMessageWindowsOfRemovedAccounts(switched);
        foreach (var accountId in gone)
        {
            AccountContentRemoved?.Invoke(this, accountId);
        }

        RefreshMessageWindows();
    }

    /// <summary>
    /// Message windows of a removed account, or of one switched to another mailbox, close: they must not keep showing its
    /// downloaded content or act on a message of the new mailbox.
    /// </summary>
    private void CloseMessageWindowsOfRemovedAccounts(HashSet<AccountId> switched)
    {
        foreach (var window in _messageWindows.Values.Distinct()
            .Where(w => !_accountSnapshot.ContainsKey(w.Key.AccountId) || switched.Contains(w.Key.AccountId)).ToList())
        {
            window.CloseForRemovedAccount();
        }
    }

    /// <summary>A selected folder that is no longer shown (flat view, folder no longer monitored) falls back to its account.</summary>
    private void KeepSelectionValid(AccountNodeViewModel node)
    {
        if (SelectedNode is FolderNodeViewModel folder && folder.AccountId == node.Settings.Id && !node.Children.Contains(folder))
        {
            SelectedNode = node;
        }
    }

    /// <summary>Saves a view option chosen from the account's context menu and applies it to the list right away.</summary>
    private async Task ChangeAccountViewAsync(AccountNodeViewModel node, AccountViewSettings view)
    {
        if (FindAccount(node.Settings.Id) is not { } current)
        {
            return;
        }

        try
        {
            var updated = await _accounts.UpdateAsync(current with { View = view }, CancellationToken.None).ConfigureAwait(true);
            _accountSnapshot = _accountSnapshot.Values.Select(a => a.Id == updated.Id ? updated : a).ToFrozenDictionary(a => a.Id);
            node.UpdateSettings(updated);
            KeepSelectionValid(node);
            UpdateQuery();
            if (_initialized)
            {
                _reloadDebouncer.Cancel();
                LastReload = ReloadMessagesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.ViewChangeFailed(_logger, node.Settings.Id, ex.GetType().Name);
            StatusMessage = Strings.Accounts_Error;
        }
    }

    /// <summary>The folder shared by every selected message, when it can be excluded from its account.</summary>
    private MessageRowViewModel? ExcludableSelection()
    {
        if (_selection.Count == 0)
        {
            return null;
        }

        var first = _selection[0];
        return FindAccount(first.Key.AccountId) is { } account
            && MonitoredFolderSelection.CanExclude(account, first.FolderId)
            && _selection.All(r => r.Key.AccountId == first.Key.AccountId && string.Equals(r.FolderId, first.FolderId, StringComparison.Ordinal))
                ? first
                : null;
    }

    public bool CanExcludeSelectedFolder => ExcludableSelection() is not null;

    /// <summary>Menu text with the folder name; an underscore in the name is not an access key.</summary>
    public string ExcludeSelectedFolderText => ExcludableSelection() is { } row
        ? UiCulture.Format(Strings.Command_ExcludeNamedFolder, row.FolderName.Replace("_", "__", StringComparison.Ordinal))
        : Strings.Command_ExcludeFolder;

    [RelayCommand(CanExecute = nameof(CanExcludeSelectedFolder))]
    private Task ExcludeSelectedFolderAsync() =>
        ExcludableSelection() is { FolderId: { } folderId } row ? ExcludeFolderAsync(row.Key.AccountId, folderId, row.FolderName) : Task.CompletedTask;

    /// <summary>After a confirmation the folder is no longer checked or shown. Nothing changes on the server.</summary>
    private async Task ExcludeFolderAsync(AccountId accountId, string folderId, string folderName)
    {
        // Hand-picked folders are chosen one by one, so their subfolders stay.
        var withSubfolders = FindAccount(accountId) is { } asked && MonitoredFolderSelection.UsesAllFolders(asked);
        var confirmed = await _dialogs.ConfirmAsync(
                Strings.ExcludeFolder_Title,
                UiCulture.Format(withSubfolders ? Strings.ExcludeFolder_Message : Strings.ExcludeFolder_MessageSingle, folderName),
                Strings.ExcludeFolder_Confirm,
                isDestructive: false).ConfigureAwait(true);
        if (!confirmed || FindAccount(accountId) is not { } current || !MonitoredFolderSelection.CanExclude(current, folderId))
        {
            return;
        }

        try
        {
            var updated = await _accounts.UpdateAsync(MonitoredFolderSelection.Exclude(current, folderId), CancellationToken.None).ConfigureAwait(true);
            _accountSnapshot = _accountSnapshot.Values.Select(a => a.Id == updated.Id ? updated : a).ToFrozenDictionary(a => a.Id);
            if (Navigation.OfType<AccountNodeViewModel>().FirstOrDefault(n => n.Settings.Id == accountId) is { } node)
            {
                node.UpdateSettings(updated);
                KeepSelectionValid(node);
            }

            UpdateQuery();

            // The next check removes the folder's messages from the local list.
            await _sync.ReloadAccountsAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.ViewChangeFailed(_logger, accountId, ex.GetType().Name);
            StatusMessage = Strings.Accounts_Error;
            return;
        }

        await RefreshCoreAsync(accountId).ConfigureAwait(true);
    }

    private Task OpenAccountSettingsAsync(AccountNodeViewModel node) => _navigator.ShowAccountSettingsAsync(node.Settings.Id);

    /// <summary>Loads the folder names of a flat account once, so the Folder column shows localized names.</summary>
    private async Task EnsureFolderLabelsAsync(AccountNodeViewModel node)
    {
        var accountId = node.Settings.Id;
        if (_folderLabels.ContainsKey(accountId) || !_folderLabelRequests.Add(accountId))
        {
            return;
        }

        try
        {
            await LoadFoldersAsync(node, CancellationToken.None).ConfigureAwait(true);
            _reloadDebouncer.Trigger();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logged by LoadFoldersAsync; the column keeps the server's folder names.
            _folderLabelRequests.Remove(accountId);
        }
    }

    /// <summary>
    /// Pictures from the internet are never loaded without a click for a message in a junk folder, nor when the kind of its
    /// folder cannot be found out.
    /// </summary>
    internal async Task<bool> AllowsAutomaticPicturesAsync(MessageRowViewModel row)
    {
        var accountId = row.Key.AccountId;
        var folders = row.Message.Summary.FolderIds;
        if (FindAccount(accountId) is not { } account)
        {
            return false;
        }

        if (account.Protocol == MailProtocol.Pop3
            || (folders.Count > 0 && folders.All(f => string.Equals(f, SyncCoordinator.InboxScopeId, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        // A folder can be created or renamed after the list was loaded.
        if (!folders.All(f => _foldersOutsideJunk.GetValueOrDefault(accountId)?.ContainsKey(f) == true)
            && Navigation.OfType<AccountNodeViewModel>().FirstOrDefault(n => n.Settings.Id == accountId) is { } node)
        {
            try
            {
                await LoadFoldersAsync(node, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Logged by LoadFoldersAsync.
                return false;
            }
        }

        return folders.Count > 0
            && _foldersOutsideJunk.TryGetValue(accountId, out var known)
            && folders.All(f => known.TryGetValue(f, out var outside) && outside);
    }

    private async Task<Dictionary<AccountId, AccountRuntimeStatus?>> LoadStatusesAsync(
        List<AccountId> accountIds,
        CancellationToken cancellationToken)
    {
        var statuses = new Dictionary<AccountId, AccountRuntimeStatus?>(accountIds.Count);
        foreach (var accountId in accountIds)
        {
            statuses[accountId] = await _cache.GetStatusAsync(accountId, cancellationToken).ConfigureAwait(false);
        }

        return statuses;
    }

    private async Task<IReadOnlyList<MailFolder>> LoadFoldersAsync(AccountNodeViewModel node, CancellationToken cancellationToken)
    {
        var settings = node.Settings;
        try
        {
            var folders = await Task.Run(
                    async () =>
                    {
                        using var lease = _providers.AcquireProvider(settings);
                        return await lease.Provider.GetFoldersAsync(cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken)
                .ConfigureAwait(true) ?? [];
            _foldersOutsideJunk[settings.Id] = MonitoredFolderSelection.FindFoldersOutsideJunk(folders);
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var folder in folders.Where(f => f is not null && !string.IsNullOrEmpty(f.Id)).Take(MonitoredFolderSelection.MaxFolders * 5))
            {
                labels.TryAdd(folder.Id, FolderNodeViewModel.LabelFor(folder));
            }

            _folderLabels[settings.Id] = labels;
            return folders;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            MainLog.FoldersFailed(_logger, settings.Id, ex.GetType().Name, (ex as MailProviderException)?.Category);
            throw;
        }
    }

    private async Task CheckSecretStoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await _secretStore.GetStatusAsync(cancellationToken).ConfigureAwait(true);
            SecretStoreWarning = status.Availability == SecretStoreAvailability.Available
                ? null
                : UiCulture.Format(Strings.Banner_SecretStoreUnavailable, DisplayTextSanitizer.CleanSingleLine(status.BackendName, 100));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            MainLog.SecretStoreCheckFailed(_logger, ex.GetType().Name);
            SecretStoreWarning = UiCulture.Format(Strings.Banner_SecretStoreUnavailable, "?");
        }
    }

    /// <summary>
    /// Queries the cache with the current filter off the UI thread and applies the newest result on the
    /// UI thread. Older results that arrive late are discarded.
    /// </summary>
    private Task ReloadMessagesAsync(CancellationToken cancellationToken)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        var queries = _currentQueries;
        var accounts = _accountSnapshot;
        var timeZone = _time.LocalTimeZone;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await LoadAsync(queries, accounts, timeZone, cancellationToken).ConfigureAwait(false);
                _dispatcher.Post(() =>
                {
                    try
                    {
                        if (version == Interlocked.Read(ref _loadVersion) && !_disposed)
                        {
                            Apply(result);
                        }

                        completion.TrySetResult();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        completion.TrySetException(ex);
                    }
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MainLog.ReloadFailed(_logger, ex.GetType().Name);
                _dispatcher.Post(() => StatusMessage = Strings.Status_LoadFailed);
                completion.TrySetException(ex);
            }
        }, CancellationToken.None);

        return completion.Task;
    }

    private async Task<LoadResult> LoadAsync(
        IReadOnlyList<MessageQuery> queries,
        FrozenDictionary<AccountId, AccountSettings> accounts,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CachedMessage> messages;
        var total = 0;
        if (queries.Count == 1)
        {
            messages = await _cache.QueryAsync(queries[0], cancellationToken).ConfigureAwait(false);
            total = await _cache.CountAsync(queries[0] with { Offset = 0 }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Each group query returns its first rows in the list order; merging them and keeping the first
            // MaxListedMessages gives the same rows a single query would have returned.
            var merged = new List<CachedMessage>();
            foreach (var query in queries)
            {
                merged.AddRange(await _cache.QueryAsync(query, cancellationToken).ConfigureAwait(false));
                total += await _cache.CountAsync(query with { Offset = 0 }, cancellationToken).ConfigureAwait(false);
            }

            var first = queries[0];
            merged.Sort((x, y) => CompareMessages(x, y, first.SortBy, first.Descending));
            messages = merged.Count > MaxListedMessages ? merged.GetRange(0, MaxListedMessages) : merged;
        }

        var counts = await LoadCountsAsync(accounts.Keys, cancellationToken).ConfigureAwait(false);

        CacheStatistics? statistics = null;
        try
        {
            statistics = await _cache.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            MainLog.StatisticsFailed(_logger, ex.GetType().Name);
        }

        // Accounts without a stored colour are shown with a stable fallback colour (not saved).
        var colors = AccountColorPalette.ResolveAccounts([.. accounts.Values]);
        var rows = new List<MessageRowViewModel>(messages.Count);
        foreach (var message in messages)
        {
            rows.Add(CreateRow(message, accounts, colors, timeZone));
        }

        return new LoadResult(rows, total, counts, statistics);
    }

    private MessageRowViewModel CreateRow(
        CachedMessage message,
        FrozenDictionary<AccountId, AccountSettings> accounts,
        IReadOnlyDictionary<AccountId, string> colors,
        TimeZoneInfo timeZone)
    {
        var accountId = message.Summary.Key.AccountId;
        accounts.TryGetValue(accountId, out var account);
        var color = account is null ? null : AccountColorBrushes.Parse(colors.GetValueOrDefault(accountId));
        var brush = color is { } solid ? _accountBrushes.Solid(solid) : AccountColorBrushes.Neutral;

        var name = account is null ? Strings.Common_UnknownAccount : DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100);
        string? folderName = null;
        if (message.Summary.FolderIds.Count > 0 && _folderLabels.TryGetValue(accountId, out var labels))
        {
            labels.TryGetValue(message.Summary.FolderIds[0], out folderName);
        }

        return new MessageRowViewModel(message, name, brush, timeZone, folderName, color);
    }

    /// <summary>Unread (effective read state) and new messages per account.</summary>
    private async Task<MailCounts> LoadCountsAsync(IEnumerable<AccountId> accountIds, CancellationToken cancellationToken)
    {
        var unread = new Dictionary<AccountId, int>();
        var fresh = new Dictionary<AccountId, int>();
        foreach (var accountId in accountIds)
        {
            unread[accountId] = await _cache.CountAsync(
                new MessageQuery { Accounts = [accountId], UnreadOnly = true }, cancellationToken).ConfigureAwait(false);
            fresh[accountId] = await _cache.CountAsync(
                new MessageQuery { Accounts = [accountId], NewOnly = true }, cancellationToken).ConfigureAwait(false);
        }

        var marked = await _cache.GetMarkedForDeleteAsync(cancellationToken).ConfigureAwait(false);
        return new MailCounts(unread, fresh, marked?.Count ?? 0);
    }

    /// <summary>Recomputes the unread and new counts without reloading the list (after marking messages read or seen).</summary>
    private async Task RefreshCountsAsync(CancellationToken cancellationToken)
    {
        var accounts = _accountSnapshot;
        var counts = await Task.Run(() => LoadCountsAsync(accounts.Keys, cancellationToken), cancellationToken).ConfigureAwait(false);
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                ApplyCounts(counts);
            }
        });
    }

    private void ApplyCounts(MailCounts counts)
    {
        var totalUnread = 0;
        var totalNew = 0;
        var perAccount = new List<AccountMailCount>();
        foreach (var node in Navigation.OfType<AccountNodeViewModel>())
        {
            node.UnreadCount = counts.Unread.TryGetValue(node.Settings.Id, out var unread) ? unread : 0;
            node.NewCount = counts.New.TryGetValue(node.Settings.Id, out var fresh) ? fresh : 0;
            totalUnread += node.UnreadCount;
            totalNew += node.NewCount;
            perAccount.Add(new AccountMailCount(node.Name, node.NewCount, node.UnreadCount));
        }

        _allAccountsNode.UnreadCount = totalUnread;
        _allAccountsNode.NewCount = totalNew;
        TotalUnread = totalUnread;
        TotalNew = totalNew;
        MarkedCount = counts.Marked;
        AccountCounts = perAccount;

        _countsLoaded = true;
        if (_acknowledgeOnFirstCounts)
        {
            _acknowledgeOnFirstCounts = false;
            if (_isWindowActive && totalNew > 0)
            {
                _acknowledgeDebouncer.Trigger();
            }
        }
    }

    private void Apply(LoadResult result)
    {
        var previouslySelected = _selection.Select(r => r.Key).ToHashSet();
        var appearance = Appearance;
        foreach (var row in result.Rows)
        {
            row.ApplyAppearance(appearance, _accountBrushes);
        }

        Messages.ReplaceAll(result.Rows);
        IsMessageListEmpty = result.Rows.Count == 0;
        MessagesReplaced?.Invoke(this, new MessagesReplacedEventArgs(previouslySelected));
        if (_messageWindows.Count > 0)
        {
            var byKey = new Dictionary<MessageKey, MessageRowViewModel>();
            foreach (var row in result.Rows)
            {
                byKey.TryAdd(row.Key, row);
            }

            foreach (var window in _messageWindows.Values.Distinct().ToList())
            {
                if (byKey.TryGetValue(window.Key, out var current))
                {
                    window.UpdateRow(current);
                }
                else
                {
                    window.Refresh();
                }
            }
        }

        MessageCountText = result.Rows.Count < result.Total
            ? UiCulture.Format(Strings.Status_MessagesShown, result.Rows.Count, result.Total)
            : UiCulture.FormatCount(nameof(Strings.Status_Messages_One)[..^4], result.Total);

        ApplyCounts(result.Counts);

        if (result.Statistics is { } statistics)
        {
            CacheInfoText = UiCulture.Format(Strings.Status_Cache, DisplayFormat.Size(statistics.DatabaseSizeBytes, approximate: false));
        }
    }

    private sealed record LoadResult(
        IReadOnlyList<MessageRowViewModel> Rows,
        int Total,
        MailCounts Counts,
        CacheStatistics? Statistics);

    private sealed record MailCounts(IReadOnlyDictionary<AccountId, int> Unread, IReadOnlyDictionary<AccountId, int> New, int Marked);

    // ----- Background events -----------------------------------------------------------------

    private void OnAccountsChanged(object? sender, EventArgs e) => _dispatcher.Post(() => _ = ReloadAccountsSafeAsync());

    private async Task ReloadAccountsSafeAsync()
    {
        // Coalesce bursts: a reload that is still waiting for the gate has not read the account list yet and will
        // see this change too, so a second waiter adds nothing.
        if (_accountsReloadQueued)
        {
            return;
        }

        try
        {
            _accountsReloadQueued = true;
            try
            {
                await _accountsReloadGate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
            }
            finally
            {
                _accountsReloadQueued = false;
            }

            try
            {
                await ReloadAccountsCoreAsync(CancellationToken.None).ConfigureAwait(true);
            }
            finally
            {
                _accountsReloadGate.Release();
            }

            UpdateQuery();
            LastReload = ReloadMessagesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OnBackgroundFailure(ex);
        }
    }

    private void OnStatusChanged(object? sender, AccountStatusChangedEventArgs e)
    {
        var status = e.Status;
        _dispatcher.Post(() =>
        {
            if (Navigation.OfType<AccountNodeViewModel>().FirstOrDefault(n => n.Settings.Id == status.AccountId) is { } node)
            {
                ApplyStatus(node, status);
                UpdateAccountSummary();
            }
        });
    }

    private void OnSyncCompleted(object? sender, SyncCompletedEventArgs e) => _reloadDebouncer.Trigger();

    /// <summary>Rule colours, categories and matched rules changed (rules saved, recomputed): reload the list (debounced).</summary>
    private void OnAnnotationsChanged(object? sender, Core.Rules.RuleAnnotationsChangedEventArgs e)
    {
        if (!_disposed)
        {
            _reloadDebouncer.Trigger();
        }
    }

    private static void ApplyStatus(AccountNodeViewModel node, AccountRuntimeStatus status)
    {
        node.State = status.State;
        node.LastError = status.LastError;
        if (status.State != AccountConnectionState.Synchronizing)
        {
            // Kept while a check runs, so the notice does not flicker.
            node.HasMissingFolders = SyncCoordinator.HasMissingFolders(status);
        }

        node.LastSuccessUtc = status.LastSuccessUtc;
    }

    private void UpdateAccountSummary()
    {
        var nodes = Navigation.OfType<AccountNodeViewModel>().ToList();
        var errors = nodes.Count(n => n.IsError);
        HasAccountErrors = errors > 0;
        AccountErrorsText = errors > 0 ? UiCulture.FormatCount(nameof(Strings.Status_AccountErrors_One)[..^4], errors) : string.Empty;

        var lastSuccess = nodes.Select(n => n.LastSuccessUtc).Where(t => t.HasValue).DefaultIfEmpty(null).Max();
        LastSyncText = UiCulture.Format(Strings.Status_LastSync, DisplayFormat.LocalDateTime(lastSuccess, _time.LocalTimeZone));
    }

    private void OnBackgroundFailure(Exception ex)
    {
        MainLog.BackgroundFailure(_logger, ex.GetType().Name);
        _dispatcher.Post(() => StatusMessage = Strings.Status_LoadFailed);
    }

    // ----- Commands --------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(HasAccounts))]
    private async Task RefreshSelectedAsync()
    {
        var accountId = SelectedNode?.AccountId ?? (_selection.Count > 0 ? _selection[0].Key.AccountId : null);
        await RefreshCoreAsync(accountId).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(HasAccounts))]
    private Task RefreshAllAsync() => RefreshCoreAsync(null);

    private async Task RefreshCoreAsync(AccountId? accountId)
    {
        StatusMessage = Strings.Status_Refreshing;
        try
        {
            await _sync.RefreshAsync(accountId, CancellationToken.None).ConfigureAwait(true);
            StatusMessage = Strings.Status_RefreshDone;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.RefreshFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Status_RefreshFailed;
        }

        _reloadDebouncer.Trigger();
    }

    [RelayCommand(CanExecute = nameof(HasAccounts))]
    private void TogglePause()
    {
        if (_sync.IsPaused)
        {
            _sync.Resume();
        }
        else
        {
            _sync.Pause();
        }

        IsPaused = _sync.IsPaused;
    }

    private bool CanMarkRead() => GetAvailability(MessageOperationKind.MarkRead).IsAllowed;

    [RelayCommand(CanExecute = nameof(CanMarkRead))]
    private Task MarkReadAsync() => ExecuteOperationAsync(MessageOperationKind.MarkRead, _selection);

    private bool CanMarkUnread() => GetAvailability(MessageOperationKind.MarkUnread).IsAllowed;

    [RelayCommand(CanExecute = nameof(CanMarkUnread))]
    private Task MarkUnreadAsync() => ExecuteOperationAsync(MessageOperationKind.MarkUnread, _selection);

    private bool CanToggleFlag() => GetAvailability(MessageOperationKind.Flag).IsAllowed;

    /// <summary>Flags the selection unless every selected message is already flagged, then unflags.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleFlag))]
    private Task ToggleFlagAsync()
    {
        var kind = _selection.All(r => r.IsFlagged == true) ? MessageOperationKind.Unflag : MessageOperationKind.Flag;
        return ExecuteOperationAsync(kind, _selection);
    }

    private bool CanMoveToTrash() => GetAvailability(MessageOperationKind.MoveToTrash).IsAllowed;

    /// <summary>Moves the selection to the Trash; asks first unless Settings > Deleting turned the confirmation off.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveToTrash))]
    private Task MoveToTrashAsync() => ConfirmAndMoveToTrashAsync(_selection);

    /// <summary>Moves the messages to the Trash after the confirmation (if enabled); the dialog names the affected accounts.</summary>
    public async Task ConfirmAndMoveToTrashAsync(IReadOnlyList<MessageRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        if (ConfirmMoveToTrash)
        {
            var keys = rows.Select(r => r.Key).ToList();
            var message = UiCulture.FormatCount(
                nameof(Strings.Confirm_Trash_Message_One)[..^4],
                rows.Count,
                OperationPlanner.DescribeAccounts(keys, FindAccount));
            var confirmed = await _dialogs.ConfirmAsync(Strings.Confirm_Trash_Title, message, Strings.Confirm_Trash_Button, isDestructive: true)
                .ConfigureAwait(true);
            if (!confirmed)
            {
                StatusMessage = Strings.Status_Cancelled;
                return;
            }
        }

        await ExecuteOperationAsync(MessageOperationKind.MoveToTrash, rows).ConfigureAwait(true);
    }

    private bool CanDeletePermanently() => IsDeletePermanentlyAvailable;

    /// <summary>
    /// Irreversible deletion ("Delete permanently" menu item, shown only where it is possible). The confirmation (unless
    /// turned off in Settings > Deleting) is stronger than for Move to Trash: it names the accounts, says that the messages
    /// cannot be restored, and Cancel is the default button.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeletePermanently))]
    private Task DeletePermanentlyAsync() => DeletePermanentlyRowsAsync(_selection, showRefusal: false);

    /// <summary>
    /// Shift+Delete, Shift+click on the Trash button or Shift+click on the delete menu item: deletes the selection
    /// permanently right away, bypassing the Trash and the mark mode, where every selected account allows it (enabled,
    /// manage mode, provider with permanent deletion, e.g. IMAP only with UIDPLUS). Otherwise the reason is shown and
    /// nothing is deleted.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task DeletePermanentlyNowAsync() => DeletePermanentlyRowsAsync(_selection, showRefusal: true);

    private async Task DeletePermanentlyRowsAsync(IReadOnlyList<MessageRowViewModel> rows, bool showRefusal)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var keys = rows.Select(r => r.Key).ToList();
        var availability = GetAvailability(MessageOperationKind.DeletePermanently, keys);
        if (!availability.IsAllowed)
        {
            StatusMessage = availability.Reason ?? string.Empty;
            if (showRefusal)
            {
                await _dialogs.ShowMessageAsync(Strings.Confirm_DeletePermanently_Title, StatusMessage).ConfigureAwait(true);
            }

            return;
        }

        if (ConfirmPermanentDelete)
        {
            var message = UiCulture.FormatCount(
                nameof(Strings.Confirm_DeletePermanently_Message_One)[..^4],
                rows.Count,
                OperationPlanner.DescribeAccounts(keys, FindAccount));
            var confirmed = await _dialogs.ConfirmAsync(
                    Strings.Confirm_DeletePermanently_Title, message, Strings.Confirm_DeletePermanently_Button, isDestructive: true)
                .ConfigureAwait(true);
            if (!confirmed)
            {
                StatusMessage = Strings.Status_Cancelled;
                return;
            }
        }

        await ExecuteOperationAsync(MessageOperationKind.DeletePermanently, rows).ConfigureAwait(true);
    }

    // ----- Delete command, marks for deletion -------------------------------------------------

    /// <summary>
    /// The Delete key, the toolbar Trash button and the Delete menu items are available for a selection in mark mode, and
    /// otherwise where the selection can be moved to the Trash or (with Shift) deleted permanently.
    /// </summary>
    private bool CanDelete() =>
        _selection.Count > 0
        && (IsMarkMode || GetAvailability(MessageOperationKind.MoveToTrash).IsAllowed || IsDeletePermanentlyAvailable);

    /// <summary>
    /// Set by the view only while the click that runs <see cref="DeleteCommand"/> is processed: Shift was held on the Trash
    /// button or a Delete menu item. Reset by the view right after that input event.
    /// </summary>
    internal bool PermanentDeleteModifier { get; set; }

    /// <summary>Delete key, Trash button, Delete menu items; with <see cref="PermanentDeleteModifier"/> (Shift+click) permanently.</summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private Task DeleteAsync() => DeleteSelectionAsync(permanent: PermanentDeleteModifier);

    /// <summary>
    /// Deletes the selection as configured: <paramref name="permanent"/> (Shift) deletes permanently at once; in
    /// <see cref="DeleteMode.MarkForDeletion"/> the selection is marked (or unmarked, when every selected message is marked
    /// already); otherwise it is moved to the Trash. A refused Move to Trash shows its reason.
    /// </summary>
    internal Task DeleteSelectionAsync(bool permanent) => DeleteRowsAsync(_selection, permanent);

    /// <summary>
    /// The Delete logic shared by the main window and the message windows: <paramref name="permanent"/> (Shift) deletes
    /// permanently at once where every account allows it (otherwise the reason is shown); in
    /// <see cref="DeleteMode.MarkForDeletion"/> the messages are marked (or unmarked when all are marked already); otherwise
    /// they are moved to the Trash after the configured confirmation. A refused Move to Trash shows its reason.
    /// </summary>
    public async Task DeleteRowsAsync(IReadOnlyList<MessageRowViewModel> rows, bool permanent)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        if (permanent)
        {
            await DeletePermanentlyRowsAsync(rows, showRefusal: true).ConfigureAwait(true);
            return;
        }

        if (IsMarkMode)
        {
            await ToggleMarksAsync(rows).ConfigureAwait(true);
            return;
        }

        var keys = rows.Select(r => r.Key).ToList();
        var availability = GetAvailability(MessageOperationKind.MoveToTrash, keys);
        if (!availability.IsAllowed)
        {
            StatusMessage = GetAvailability(MessageOperationKind.DeletePermanently, keys).IsAllowed
                ? (availability.Reason ?? string.Empty) + " " + Strings.Tip_ShiftDeletesPermanently
                : availability.Reason ?? string.Empty;
            return;
        }

        await ConfirmAndMoveToTrashAsync(rows).ConfigureAwait(true);
    }

    /// <summary>Marks the messages for deletion, or unmarks them when every one of them is marked already.</summary>
    internal async Task ToggleMarksAsync(IReadOnlyList<MessageRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var keys = rows.Select(r => r.Key).Distinct().ToList();
        if (keys.Count == 0)
        {
            return;
        }

        var mark = !rows.All(r => r.IsMarkedForDelete);
        if (!await SetMarksAsync(keys, mark).ConfigureAwait(true))
        {
            return;
        }

        StatusMessage = UiCulture.FormatCount(
            mark ? nameof(Strings.Status_MarkedNow_One)[..^4] : nameof(Strings.Status_UnmarkedNow_One)[..^4], keys.Count);
    }

    /// <summary>Stores the marks off the UI thread and updates the shown rows and the count; false when the cache write failed.</summary>
    private async Task<bool> SetMarksAsync(List<MessageKey> keys, bool mark)
    {
        try
        {
            await Task.Run(() => _cache.SetMarkedForDeleteAsync(keys, mark, CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.MarkFailed(_logger, keys.Count, ex.GetType().Name);
            StatusMessage = Strings.Status_MarkFailed;
            return false;
        }

        var set = keys.ToHashSet();
        foreach (var row in Messages.Where(r => set.Contains(r.Key)))
        {
            row.IsMarkedForDelete = mark;
        }

        foreach (var window in _messageWindows.Values.Distinct().Where(w => set.Contains(w.Key)))
        {
            window.Row.IsMarkedForDelete = mark;
        }

        _countsDebouncer.Trigger();
        return true;
    }

    private bool CanDeleteMarked() => MarkedCount > 0;

    /// <summary>
    /// A message moved or deleted with a confirmed outcome loses its mark at once (the next sync would remove it anyway), so
    /// the count drops and a second "Delete marked" before that sync does not send it again. A failure is only logged.
    /// </summary>
    private async Task ClearMarksAfterDeleteAsync(List<MessageKey> keys)
    {
        var set = keys.ToHashSet();
        if (!Messages.Any(r => r.IsMarkedForDelete && set.Contains(r.Key)) && MarkedCount == 0)
        {
            return;
        }

        try
        {
            await Task.Run(() => _cache.SetMarkedForDeleteAsync(keys, false, CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.MarkFailed(_logger, keys.Count, ex.GetType().Name);
            return;
        }

        foreach (var row in Messages.Where(r => set.Contains(r.Key)))
        {
            row.IsMarkedForDelete = false;
        }

        _countsDebouncer.Trigger();
    }

    /// <summary>
    /// "Delete marked (N)": moves every message marked for deletion, in every account (also those not shown in the current
    /// list), to the Trash as one batch: one request per account through the operation service, after a single confirmation
    /// (unless turned off) that names the count and the accounts. Accounts that cannot move to the Trash (read-only,
    /// disabled, POP3 or an IMAP server without MOVE) are skipped and keep their marks; the confirmation says so. Marks of
    /// messages that were not moved stay; moved messages disappear with the next synchronization.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeleteMarked))]
    private async Task DeleteMarkedAsync()
    {
        IReadOnlyList<MessageKey> marked;
        try
        {
            marked = await Task.Run(() => _cache.GetMarkedForDeleteAsync(CancellationToken.None)).ConfigureAwait(true) ?? [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.MarkFailed(_logger, 0, ex.GetType().Name);
            StatusMessage = Strings.Status_MarkFailed;
            return;
        }

        if (marked.Count == 0)
        {
            MarkedCount = 0;
            return;
        }

        var allowed = new List<MessageKey>();
        var skipped = 0;
        var skippedCanDeletePermanently = false;
        string? refusal = null;
        foreach (var group in marked.GroupBy(k => k.AccountId))
        {
            var keys = group.ToList();
            var availability = OperationPlanner.Evaluate(keys, MessageOperationKind.MoveToTrash, FindAccount, CapabilitiesOf);
            if (availability.IsAllowed)
            {
                allowed.AddRange(keys);
            }
            else
            {
                skipped += keys.Count;
                refusal ??= availability.Reason;
                skippedCanDeletePermanently |=
                    OperationPlanner.Evaluate(keys, MessageOperationKind.DeletePermanently, FindAccount, CapabilitiesOf).IsAllowed;
            }
        }

        // "Delete marked" never deletes permanently; where that would be possible (POP3 DELE, IMAP UIDPLUS) the user is told
        // how to do it explicitly (Shift+Delete on the selected messages, with its own confirmation).
        var hint = skippedCanDeletePermanently ? Environment.NewLine + Environment.NewLine + Strings.Confirm_DeleteMarked_PermanentHint : string.Empty;
        if (allowed.Count == 0)
        {
            StatusMessage = refusal ?? string.Empty;
            await _dialogs.ShowMessageAsync(Strings.Confirm_DeleteMarked_Title, StatusMessage + hint).ConfigureAwait(true);
            return;
        }

        if (ConfirmMoveToTrash || skipped > 0)
        {
            var message = UiCulture.FormatCount(
                nameof(Strings.Confirm_DeleteMarked_Message_One)[..^4],
                allowed.Count,
                OperationPlanner.DescribeAccounts(allowed, FindAccount));
            if (skipped > 0)
            {
                message += Environment.NewLine + Environment.NewLine
                    + UiCulture.FormatCount(nameof(Strings.Confirm_DeleteMarked_Skipped_One)[..^4], skipped, refusal ?? string.Empty)
                    + hint;
            }

            var confirmed = await _dialogs.ConfirmAsync(Strings.Confirm_DeleteMarked_Title, message, Strings.Confirm_Trash_Button, isDestructive: true)
                .ConfigureAwait(true);
            if (!confirmed)
            {
                StatusMessage = Strings.Status_Cancelled;
                return;
            }
        }

        var allowedSet = allowed.ToHashSet();
        await ExecuteOperationAsync(MessageOperationKind.MoveToTrash, allowed, [.. Messages.Where(r => allowedSet.Contains(r.Key))])
            .ConfigureAwait(true);
        _countsDebouncer.Trigger();
    }

    /// <summary>Removes every mark for deletion (Message menu, toolbar flyout).</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteMarked))]
    private async Task UnmarkAllAsync()
    {
        IReadOnlyList<MessageKey> marked;
        try
        {
            marked = await Task.Run(() => _cache.GetMarkedForDeleteAsync(CancellationToken.None)).ConfigureAwait(true) ?? [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.MarkFailed(_logger, 0, ex.GetType().Name);
            StatusMessage = Strings.Status_MarkFailed;
            return;
        }

        if (marked.Count > 0 && await SetMarksAsync([.. marked], mark: false).ConfigureAwait(true))
        {
            StatusMessage = UiCulture.FormatCount(nameof(Strings.Status_UnmarkedNow_One)[..^4], marked.Count);
        }
    }

    /// <summary>
    /// Runs the operation with one request per account. Rows show pending immediately and the final
    /// outcome afterwards; nothing is removed from the list until a synchronization confirms it.
    /// </summary>
    public Task ExecuteOperationAsync(MessageOperationKind kind, IReadOnlyList<MessageRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return ExecuteOperationAsync(kind, [.. rows.Select(r => r.Key)], rows);
    }

    /// <summary>
    /// Runs the operation on <paramref name="keys"/> (one request per account); <paramref name="rows"/> are the shown rows of
    /// those keys, which display the pending and final state. Keys without a shown row (for example marked messages of
    /// another account in "Delete marked") are processed all the same.
    /// </summary>
    private async Task ExecuteOperationAsync(MessageOperationKind kind, List<MessageKey> keys, IReadOnlyList<MessageRowViewModel> rows)
    {
        var availability = OperationPlanner.Evaluate(keys, kind, FindAccount, CapabilitiesOf);
        if (!availability.IsAllowed)
        {
            StatusMessage = availability.Reason ?? string.Empty;
            return;
        }

        var confirmed = 0;
        var failed = 0;
        IReadOnlyList<MessageKey> serverKeys = keys;
        IReadOnlyList<MessageRowViewModel> serverRows = rows;
        var isReadState = kind is MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread;
        if (isReadState)
        {
            // Accounts without a server read state (POP3), read-only or disabled accounts: the read state is kept locally.
            var localKeys = keys.Where(k => !UsesServerReadState(k.AccountId)).Distinct().ToList();
            var localSet = localKeys.ToHashSet();
            serverKeys = [.. keys.Where(k => !localSet.Contains(k))];
            serverRows = [.. rows.Where(r => !localSet.Contains(r.Key))];
            if (localKeys.Count > 0)
            {
                if (await SetLocalReadAsync(localKeys, kind == MessageOperationKind.MarkRead).ConfigureAwait(true))
                {
                    confirmed += localKeys.Count;
                }
                else
                {
                    failed += localKeys.Count;
                }
            }
        }

        var rowsByKey = serverRows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var row in serverRows)
        {
            row.SetOperationStatus(kind, OperationState.Pending);
        }

        var affectedAccounts = new HashSet<AccountId>();
        var confirmedKeys = new List<MessageKey>();
        foreach (var request in OperationPlanner.BuildRequests(serverKeys, kind, Guid.NewGuid))
        {
            var pending = request.Messages.ToHashSet();
            try
            {
                var result = await _operations.ExecuteAsync(request, CancellationToken.None).ConfigureAwait(true);
                foreach (var outcome in result.Outcomes)
                {
                    if (!pending.Remove(outcome.Key))
                    {
                        continue;
                    }

                    SetStatus(rowsByKey, outcome.Key, kind, outcome.State);
                    if (outcome.State == OperationState.Confirmed)
                    {
                        confirmed++;
                        confirmedKeys.Add(outcome.Key);
                        affectedAccounts.Add(request.AccountId);
                        if (isReadState)
                        {
                            // The operation service stored the confirmed state as the local read state as well.
                            ApplyReadStateToRows([outcome.Key], kind == MessageOperationKind.MarkRead);
                        }
                    }
                    else
                    {
                        failed++;
                        MainLog.OperationOutcome(_logger, request.OperationId, kind, outcome.State, outcome.ErrorCode);
                    }
                }

                // A key without an outcome may or may not have been processed remotely.
                foreach (var missing in pending)
                {
                    SetStatus(rowsByKey, missing, kind, OperationState.Ambiguous);
                    failed++;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MainLog.OperationFailed(_logger, request.OperationId, kind, ex.GetType().Name);
                foreach (var key in pending)
                {
                    SetStatus(rowsByKey, key, kind, OperationState.Failed);
                    failed++;
                }
            }
        }

        var operation = DisplayFormat.OperationKind(kind);
        if (failed == 0)
        {
            StatusMessage = UiCulture.Format(Strings.Status_OperationDone, operation, confirmed);
        }
        else
        {
            StatusMessage = UiCulture.Format(Strings.Status_OperationFailed, operation, failed, keys.Count);
            _notifier.ShowError(Strings.Notify_OperationFailedTitle, StatusMessage);
        }

        if (kind.IsDestructive() && confirmedKeys.Count > 0)
        {
            await ClearMarksAfterDeleteAsync(confirmedKeys).ConfigureAwait(true);
        }

        RefreshMessageWindows();
        _reloadDebouncer.Trigger();
        if (isReadState)
        {
            _countsDebouncer.Trigger();
        }

        if (kind.IsDestructive())
        {
            foreach (var accountId in affectedAccounts)
            {
                _ = RefreshAfterOperationAsync(accountId);
            }
        }
    }

    // ----- Local read state and "new" -------------------------------------------------------

    /// <summary>True when Mark read/unread of the account's messages goes to the server (else it is kept locally).</summary>
    private bool UsesServerReadState(AccountId accountId) =>
        FindAccount(accountId) is { } account && OperationPlanner.UsesServerReadState(account, CapabilitiesOf(account));

    /// <summary>Stores the local read state off the UI thread and updates the shown rows; false when the cache write failed.</summary>
    private async Task<bool> SetLocalReadAsync(List<MessageKey> keys, bool read)
    {
        try
        {
            await Task.Run(() => _cache.SetLocalReadAsync(keys, read, CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.LocalReadFailed(_logger, keys.Count, ex.GetType().Name);
            return false;
        }

        ApplyReadStateToRows(keys, read);
        return true;
    }

    /// <summary>Updates every shown row of the keys (list and message windows) in place; a read message is no longer new.</summary>
    private void ApplyReadStateToRows(IReadOnlyCollection<MessageKey> keys, bool read)
    {
        var set = keys as IReadOnlySet<MessageKey> ?? keys.ToHashSet();
        foreach (var row in Messages.Where(r => set.Contains(r.Key)))
        {
            row.ApplyReadState(read, row.IsNew && !read);
        }

        foreach (var window in _messageWindows.Values.Distinct().Where(w => set.Contains(w.Key)))
        {
            window.Row.ApplyReadState(read, window.Row.IsNew && !read);
        }
    }

    /// <summary>Restarts the preview pane's mark-read delay for a single selected unread message (Settings > Reading).</summary>
    private void ScheduleMarkReadOnView()
    {
        _markReadDebouncer.Cancel();
        _markReadCandidate = null;
        if (MarkReadOnView != MarkReadOnViewMode.PreviewAndWindow || !IsPreviewVisible || _selection.Count != 1)
        {
            return;
        }

        var row = _selection[0];
        if (row.IsUnread || row.IsNew)
        {
            _markReadCandidate = row.Key;
            _markReadDebouncer.Trigger();
        }
    }

    /// <summary>The delay elapsed: marks the message read when it is still the only selected message in the preview.</summary>
    private void MarkSelectionReadAfterDelay()
    {
        if (_disposed || !IsPreviewVisible || _selection.Count != 1 || _selection[0].Key != _markReadCandidate)
        {
            return;
        }

        _markReadCandidate = null;
        LastViewedMark = MarkViewedAsync([_selection[0]]);
    }

    /// <summary>
    /// The user viewed the messages: they are marked read locally (and no longer new). With
    /// <see cref="MarkReadOnServerOnView"/> the server is asked too, where the account allows it; a failure there is only
    /// logged (viewing must not raise error dialogs).
    /// </summary>
    internal async Task MarkViewedAsync(IReadOnlyList<MessageRowViewModel> rows)
    {
        var targets = rows.Where(r => r.IsUnread || r.IsNew).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var keys = targets.Select(r => r.Key).Distinct().ToList();
        if (!await SetLocalReadAsync(keys, read: true).ConfigureAwait(true))
        {
            return;
        }

        _countsDebouncer.Trigger();
        if (!MarkReadOnServerOnView)
        {
            return;
        }

        var serverKeys = targets
            .Where(r => r.Message.Summary.IsRead != true && UsesServerReadState(r.Key.AccountId))
            .Select(r => r.Key)
            .Distinct()
            .ToList();
        foreach (var request in OperationPlanner.BuildRequests(serverKeys, MessageOperationKind.MarkRead, Guid.NewGuid))
        {
            try
            {
                var result = await _operations.ExecuteAsync(request, CancellationToken.None).ConfigureAwait(true);
                foreach (var outcome in result.Outcomes.Where(o => o.State != OperationState.Confirmed))
                {
                    MainLog.OperationOutcome(_logger, request.OperationId, request.Kind, outcome.State, outcome.ErrorCode);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MainLog.OperationFailed(_logger, request.OperationId, request.Kind, ex.GetType().Name);
            }
        }
    }

    /// <summary>Opening a message in a window marks it read unless the setting says never.</summary>
    private void MarkOpenedInWindow(MessageRowViewModel row)
    {
        if (MarkReadOnView != MarkReadOnViewMode.Never)
        {
            LastViewedMark = MarkViewedAsync([row]);
        }
    }

    /// <summary>Tray menu "Mark all as seen": every new message is acknowledged now.</summary>
    [RelayCommand]
    private Task MarkAllSeenAsync() => AcknowledgeNewAsync(CancellationToken.None);

    /// <summary>Clears the new flag of every message and updates the shown rows and counts.</summary>
    private async Task AcknowledgeNewAsync(CancellationToken cancellationToken)
    {
        int cleared;
        try
        {
            cleared = await Task.Run(() => _cache.ClearAllNewAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            MainLog.AcknowledgeFailed(_logger, ex.GetType().Name);
            return;
        }

        MainLog.NewAcknowledged(_logger, cleared);
        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (var row in Messages.Where(r => r.IsNew))
            {
                row.ApplyReadState(row.IsRead, isNew: false);
            }

            foreach (var window in _messageWindows.Values.Distinct())
            {
                window.Row.ApplyReadState(window.Row.IsRead, isNew: false);
            }

            // The tray updates at once; the debounced refresh then confirms the counts from the cache.
            foreach (var node in Navigation.OfType<AccountNodeViewModel>())
            {
                node.NewCount = 0;
            }

            _allAccountsNode.NewCount = 0;
            TotalNew = 0;
            AccountCounts = [.. AccountCounts.Select(c => c with { New = 0 })];
            NewMailAcknowledged?.Invoke(this, EventArgs.Empty);
            _countsDebouncer.Trigger();
        });
    }

    private static void SetStatus(
        Dictionary<MessageKey, List<MessageRowViewModel>> rowsByKey,
        MessageKey key,
        MessageOperationKind kind,
        OperationState state)
    {
        if (rowsByKey.TryGetValue(key, out var matches))
        {
            foreach (var row in matches)
            {
                row.SetOperationStatus(kind, state);
            }
        }
    }

    private async Task RefreshAfterOperationAsync(AccountId accountId)
    {
        try
        {
            await _sync.RefreshAsync(accountId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.RefreshFailed(_logger, ex.GetType().Name);
        }
    }

    private bool CanUseSingleMessage() => SingleSelectionReason(requireRawMime: false) is null;

    [RelayCommand(CanExecute = nameof(CanUseSingleMessage))]
    private Task ViewHeadersAsync() => _selection.Count == 1 ? ShowHeadersAsync(_selection[0]) : Task.CompletedTask;

    public async Task ShowHeadersAsync(MessageRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (FindAccount(row.Key.AccountId) is not { } account)
        {
            return;
        }

        try
        {
            var headers = await Task.Run(async () =>
                {
                    using var lease = _providers.AcquireProvider(account);
                    return await lease.Provider.GetHeadersAsync(row.Key, CancellationToken.None).ConfigureAwait(false);
                })
                .ConfigureAwait(true);
            var text = SafeHeaderFormatter.Format(headers);
            await _dialogs.ShowTextAsync(UiCulture.Format(Strings.Headers_Title, row.Subject), text).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.HeadersFailed(_logger, row.Key.AccountId, ex.GetType().Name, (ex as MailProviderException)?.Category);
            StatusMessage = Strings.Status_HeadersFailed;
            await _dialogs.ShowMessageAsync(Strings.Headers_ErrorTitle, Strings.Status_HeadersFailed).ConfigureAwait(true);
        }
    }

    private bool CanSaveAsEml() => SingleSelectionReason(requireRawMime: true) is null;

    /// <summary>Downloads the raw message and lets the user choose where to save it. The file is never opened.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveAsEml))]
    private Task SaveAsEmlAsync() => _selection.Count == 1 ? SaveMessageAsEmlAsync(_selection[0]) : Task.CompletedTask;

    public async Task SaveMessageAsEmlAsync(MessageRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (FindAccount(row.Key.AccountId) is not { } account || SingleMessageReason(row.Key, requireRawMime: true) is not null)
        {
            return;
        }

        try
        {
            using var buffer = new LimitedMemoryStream(MaxSaveBytes);
            await Task.Run(async () =>
                {
                    using var lease = _providers.AcquireProvider(account);
                    await lease.Provider.DownloadRawMessageAsync(row.Key, buffer, MaxSaveBytes, CancellationToken.None).ConfigureAwait(false);
                })
                .ConfigureAwait(true);
            var content = buffer.TryGetBuffer(out var segment) ? segment.AsMemory() : buffer.ToArray();
            var saved = await _dialogs.SaveFileAsync(
                    AttachmentFileNameSanitizer.SuggestEmlFileName(row.Message.Summary.Subject),
                    Strings.Save_FileTypeName,
                    "eml",
                    content)
                .ConfigureAwait(true);
            StatusMessage = saved ? Strings.Status_Saved : Strings.Status_Cancelled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.SaveFailed(_logger, row.Key.AccountId, ex.GetType().Name, (ex as MailProviderException)?.Category);
            StatusMessage = ex is MessageTooLargeException or MailProviderException { Category: ProviderErrorCategory.LimitExceeded }
                ? Strings.Status_SaveTooLarge
                : Strings.Status_SaveFailed;
            await _dialogs.ShowMessageAsync(Strings.Save_ErrorTitle, StatusMessage).ConfigureAwait(true);
        }
    }

    private bool HasSelection() => _selection.Count > 0;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task CopySenderAsync() => CopyAsync(_selection.Select(r => r.SenderAddress), Strings.Status_CopiedSender);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task CopySubjectAsync() => CopyAsync(_selection.Select(r => r.Subject), Strings.Status_CopiedSubject);

    private async Task CopyAsync(IEnumerable<string> values, string doneMessage)
    {
        var text = string.Join(Environment.NewLine, values.Where(v => v.Length > 0).Distinct(StringComparer.Ordinal));
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            await _clipboard.SetTextAsync(text).ConfigureAwait(true);
            StatusMessage = doneMessage;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.ClipboardFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Status_ClipboardFailed;
        }
    }

    [RelayCommand]
    private void TogglePreview() => IsPreviewVisible = !IsPreviewVisible;

    /// <summary>Ctrl+Shift+U: the global "Unread only" filter (overrides the accounts' read filters while on).</summary>
    [RelayCommand]
    private void ToggleUnreadOnly() => UnreadOnly = !UnreadOnly;

    // ----- Message windows ------------------------------------------------------------------

    private bool HasSingleSelection() => _selection.Count == 1;

    /// <summary>Message menu / context menu "Open in new window": available in every open mode.</summary>
    [RelayCommand(CanExecute = nameof(HasSingleSelection))]
    private void OpenSelectedInWindow()
    {
        if (_selection.Count == 1)
        {
            OpenMessageWindow(_selection[0], reuseReadingWindow: OpenMode == MessageOpenMode.SingleClickOpensWindow, activate: true);
        }
    }

    /// <summary>
    /// Handles a click, double-click or Enter on a message according to <see cref="OpenMode"/>. Returns true when a
    /// message window was opened, updated or focused. Opening marks the message read in this application unless
    /// <see cref="MarkReadOnView"/> is <see cref="MarkReadOnViewMode.Never"/>; the server only with
    /// <see cref="MarkReadOnServerOnView"/>.
    /// <list type="bullet">
    /// <item>Double-click mode: double-click and Enter open the message in its own window (or focus the window that shows it).</item>
    /// <item>Single-click mode: a plain click opens or updates the reading window without taking the focus from the list;
    /// double-click and Enter do the same and bring it to the front. Ctrl/Shift clicks only select.</item>
    /// <item>Preview pane only: nothing opens.</item>
    /// </list>
    /// Only a single selected message is opened; with several selected messages nothing opens.
    /// </summary>
    internal bool ActivateMessage(MessageRowViewModel row, MessageActivation activation)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (activation == MessageActivation.ModifiedClick || _selection.Count > 1)
        {
            return false;
        }

        return OpenMode switch
        {
            MessageOpenMode.DoubleClickOpensWindow when activation is MessageActivation.DoubleClick or MessageActivation.Keyboard =>
                OpenMessageWindow(row, reuseReadingWindow: false, activate: true),
            MessageOpenMode.SingleClickOpensWindow => OpenMessageWindow(row, reuseReadingWindow: true, activate: activation != MessageActivation.Click),
            _ => false,
        };
    }

    /// <summary>Opens <paramref name="row"/> in a message window, or focuses the window that already shows it.</summary>
    internal bool OpenMessageWindow(MessageRowViewModel row, bool reuseReadingWindow, bool activate)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_messageWindows.TryGetValue(row.Key, out var existing))
        {
            if (activate)
            {
                existing.RequestActivation();
            }

            MarkOpenedInWindow(row);
            return true;
        }

        if (reuseReadingWindow && _followWindow is { IsOpen: true } reading)
        {
            Navigate(reading, row);
            if (activate)
            {
                reading.RequestActivation();
            }

            return true;
        }

        if (FindAccount(row.Key.AccountId) is null)
        {
            StatusMessage = Strings.Reason_AccountMissing;
            return false;
        }

        if (_messageWindows.Values.Distinct().Count() >= MaxMessageWindows)
        {
            StatusMessage = UiCulture.Format(Strings.Status_TooManyMessageWindows, MaxMessageWindows);
            return false;
        }

        var preview = new PreviewViewModel(_providers, _messageReader, _launcher, _dialogs, _time, _logger, _configuration, _formattedView, _pictureLoader, AllowsAutomaticPicturesAsync);
        var window = new MessageWindowViewModel(this, row, preview);
        _messageWindows[row.Key] = window;
        if (reuseReadingWindow)
        {
            _followWindow = window;
        }

        try
        {
            _navigator.ShowMessageWindow(window, activate);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.MessageWindowFailed(_logger, ex.GetType().Name);
            _messageWindows.Remove(row.Key);
            if (ReferenceEquals(_followWindow, window))
            {
                _followWindow = null;
            }

            window.Dispose();
            StatusMessage = Strings.Notify_WindowFailed;
            return false;
        }

        _ = window.LoadAsync();
        MarkOpenedInWindow(row);
        return true;
    }

    /// <summary>Those of the messages that are read, deleted or moved away.</summary>
    internal async Task<IReadOnlyCollection<MessageKey>> GetHandledAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        return await Task.Run(
            async () =>
            {
                var handled = new HashSet<MessageKey>();
                foreach (var key in keys)
                {
                    if (await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false) is not { } cached
                        || cached.IsEffectivelyRead
                        || NotificationCoordinator.IsHandledByOperation(cached.Local))
                    {
                        handled.Add(key);
                    }
                }

                return handled;
            },
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Selects a message in the list. The current view stays when it lists the message and the other announced ones; otherwise
    /// the search is cleared and All accounts is shown, and "Unread only" is switched off if it still hides the message. A
    /// message the list cannot show (for example an account that lists flagged messages only) opens in its own window.
    /// </summary>
    /// <returns>False when the message is no longer cached.</returns>
    internal async Task<bool> RevealMessageAsync(MessageKey key, IReadOnlyList<MessageKey> announced, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(announced);
        if (await Task.Run(() => _cache.GetAsync(key, cancellationToken), cancellationToken).ConfigureAwait(true) is null || _disposed)
        {
            return false;
        }

        var handled = await GetHandledAsync(announced, cancellationToken).ConfigureAwait(true);
        List<MessageKey> wanted = [key, .. announced.Except(handled)];

        await ReloadNowAsync(cancellationToken).ConfigureAwait(true);
        var listed = Messages.Select(r => r.Key).ToHashSet();
        if (!wanted.TrueForAll(listed.Contains))
        {
            SearchText = string.Empty;
            SelectedNode = _allAccountsNode;
            await ReloadNowAsync(cancellationToken).ConfigureAwait(true);
            if (UnreadOnly && Messages.All(r => r.Key != key))
            {
                UnreadOnly = false;
                await ReloadNowAsync(cancellationToken).ConfigureAwait(true);
            }
        }

        if (_disposed)
        {
            return false;
        }

        if (Messages.FirstOrDefault(r => r.Key == key) is { } row)
        {
            RevealRequested?.Invoke(this, row);
            return true;
        }

        return await OpenMessageByKeyAsync(key, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Reloads the list and waits until a load that started now or later was applied.</summary>
    private async Task ReloadNowAsync(CancellationToken cancellationToken)
    {
        // A load that a newer one overtook is discarded; the newer one has the same or a later query, so wait for one of ours.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _searchDebouncer.Cancel();
            _reloadDebouncer.Cancel();
            var reload = ReloadMessagesAsync(cancellationToken);
            var version = Interlocked.Read(ref _loadVersion);
            LastReload = reload;
            await reload.ConfigureAwait(true);
            if (version == Interlocked.Read(ref _loadVersion))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Opens a message that need not be in the current list in a message window, in every open mode.
    /// False when it is no longer cached or no window could be opened.
    /// </summary>
    internal async Task<bool> OpenMessageByKeyAsync(MessageKey key, CancellationToken cancellationToken)
    {
        if (Messages.FirstOrDefault(r => r.Key == key) is { } shown)
        {
            return OpenMessageWindow(shown, reuseReadingWindow: false, activate: true);
        }

        var cached = await Task.Run(() => _cache.GetAsync(key, cancellationToken), cancellationToken).ConfigureAwait(true);
        if (cached is null || _disposed)
        {
            return false;
        }

        var accounts = _accountSnapshot;
        var row = CreateRow(cached, accounts, AccountColorPalette.ResolveAccounts([.. accounts.Values]), _time.LocalTimeZone);
        return OpenMessageWindow(row, reuseReadingWindow: false, activate: true);
    }

    public MessageRowViewModel? FindAdjacent(MessageKey key, int offset)
    {
        var rows = DisplayOrderProvider?.Invoke() ?? Messages;
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index].Key == key)
            {
                var target = index + offset;
                return target >= 0 && target < rows.Count ? rows[target] : null;
            }
        }

        return null;
    }

    public void Navigate(MessageWindowViewModel window, MessageRowViewModel target)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(target);
        if (target.Key == window.Key)
        {
            return;
        }

        if (_messageWindows.TryGetValue(target.Key, out var other) && !ReferenceEquals(other, window))
        {
            other.RequestActivation();
            return;
        }

        if (_messageWindows.TryGetValue(window.Key, out var mapped) && ReferenceEquals(mapped, window))
        {
            _messageWindows.Remove(window.Key);
        }

        _messageWindows[target.Key] = window;
        _ = window.ShowMessageAsync(target);
        MarkOpenedInWindow(target);
    }

    public void OnMessageWindowClosed(MessageWindowViewModel window, WindowPlacement? placement)
    {
        ArgumentNullException.ThrowIfNull(window);
        foreach (var key in _messageWindows.Where(p => ReferenceEquals(p.Value, window)).Select(p => p.Key).ToList())
        {
            _messageWindows.Remove(key);
        }

        if (ReferenceEquals(_followWindow, window))
        {
            _followWindow = null;
        }

        if (placement is not null && !_disposed)
        {
            _messageWindowPlacement = placement;
            _ = SaveMessageWindowPlacementAsync(placement);
        }
    }

    private async Task SaveMessageWindowPlacementAsync(WindowPlacement placement)
    {
        try
        {
            await _configuration.UpdateUiAsync(ui => ui with { MessageWindow = placement }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.PlacementSaveFailed(_logger, ex.GetType().Name);
        }
    }

    private void RefreshMessageWindows()
    {
        foreach (var window in _messageWindows.Values.Distinct().ToList())
        {
            window.Refresh();
        }
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private Task OpenSettingsAsync() => _navigator.ShowSettingsAsync();

    [RelayCommand]
    private Task OpenAccountsAsync() => _navigator.ShowAccountsAsync();

    [RelayCommand]
    private Task OpenDiagnosticsAsync() => _navigator.ShowDiagnosticsAsync();

    /// <summary>Tools > Rules (Ctrl+R).</summary>
    [RelayCommand]
    private Task OpenRulesAsync() => _navigator.ShowRulesAsync();

    /// <summary>Message context menu "Create rule from message…": a new rule prefilled with the sender and subject.</summary>
    [RelayCommand(CanExecute = nameof(HasSingleSelection))]
    private Task CreateRuleFromMessageAsync()
    {
        if (_selection.Count != 1)
        {
            return Task.CompletedTask;
        }

        var row = _selection[0];
        var summary = row.Message.Summary;
        return _navigator.ShowRulesAsync(new RuleSeed(row.Key.AccountId, summary.From?.Address, summary.Subject));
    }

    /// <summary>True when the import from PopMan and Thunderbird is available (File menu, empty state).</summary>
    public bool CanImport => _importLauncher is not null;

    [RelayCommand]
    private Task ImportFromPopManAsync() => ImportAsync(Core.Import.ImportSourceKind.PopMan);

    [RelayCommand]
    private Task ImportFromThunderbirdAsync() => ImportAsync(Core.Import.ImportSourceKind.Thunderbird);

    private async Task ImportAsync(Core.Import.ImportSourceKind source)
    {
        if (_importLauncher is null)
        {
            return;
        }

        try
        {
            var outcome = await _importLauncher.ImportAsync(source, CancellationToken.None).ConfigureAwait(true);
            if (outcome.OpenAccounts)
            {
                await _navigator.ShowAccountsAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.ImportFailed(_logger, ex.GetType().Name);
            var title = source == Core.Import.ImportSourceKind.PopMan ? Strings.Import_Title_PopMan : Strings.Import_Title_Thunderbird;
            await _dialogs.ShowMessageAsync(title, UiCulture.Format(Strings.Import_Error_Apply, Strings.Import_Notice_Other)).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void Exit() => _navigator.RequestExit();

    [RelayCommand]
    private void DismissSecretStoreWarning() => SecretStoreWarning = null;

    /// <summary>Opens the account wizard (File menu, empty state).</summary>
    [RelayCommand]
    private async Task AddAccountAsync()
    {
        try
        {
            var added = await _wizard.AddAccountAsync(CancellationToken.None).ConfigureAwait(true);
            if (added is not null)
            {
                StatusMessage = Strings.Accounts_Added;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.AddAccountFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Accounts_Error;
            _notifier.ShowError(Strings.Notify_ErrorTitle, Strings.Accounts_Error);
        }
    }

    [RelayCommand]
    private async Task AddDemoAccountsAsync()
    {
        try
        {
            var created = await DemoAccountSeeder.SeedIfEmptyAsync(_accounts, CancellationToken.None).ConfigureAwait(true);
            MainLog.DemoAccountsSeeded(_logger, created);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MainLog.DemoSeedFailed(_logger, ex.GetType().Name);
            StatusMessage = Strings.Status_DemoFailed;
        }
    }
}

internal static partial class MainLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "The import window failed ({ErrorType})")]
    public static partial void ImportFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Provider for account {AccountId} is unavailable ({ErrorType})")]
    public static partial void ProviderUnavailable(ILogger logger, AccountId accountId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loading folders of account {AccountId} failed ({ErrorType}, category {Category})")]
    public static partial void FoldersFailed(ILogger logger, AccountId accountId, string errorType, ProviderErrorCategory? category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret store status check failed ({ErrorType})")]
    public static partial void SecretStoreCheckFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reloading the message list failed ({ErrorType})")]
    public static partial void ReloadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading cache statistics failed ({ErrorType})")]
    public static partial void StatisticsFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background UI task failed ({ErrorType})")]
    public static partial void BackgroundFailure(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Manual refresh failed ({ErrorType})")]
    public static partial void RefreshFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operation {OperationId} ({Kind}): a message ended as {State} ({ErrorCode})")]
    public static partial void OperationOutcome(ILogger logger, Guid operationId, MessageOperationKind kind, OperationState state, string? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operation {OperationId} ({Kind}) failed ({ErrorType})")]
    public static partial void OperationFailed(ILogger logger, Guid operationId, MessageOperationKind kind, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loading headers of a message of account {AccountId} failed ({ErrorType}, category {Category})")]
    public static partial void HeadersFailed(ILogger logger, AccountId accountId, string errorType, ProviderErrorCategory? category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving a message of account {AccountId} failed ({ErrorType}, category {Category})")]
    public static partial void SaveFailed(ILogger logger, AccountId accountId, string errorType, ProviderErrorCategory? category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Clipboard access failed ({ErrorType})")]
    public static partial void ClipboardFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Adding an account failed ({ErrorType})")]
    public static partial void AddAccountFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo accounts created: {Count}")]
    public static partial void DemoAccountsSeeded(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Creating demo accounts failed ({ErrorType})")]
    public static partial void DemoSeedFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Changing the view settings of account {AccountId} failed ({ErrorType})")]
    public static partial void ViewChangeFailed(ILogger logger, AccountId accountId, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening a message window failed ({ErrorType})")]
    public static partial void MessageWindowFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving the message window position failed ({ErrorType})")]
    public static partial void PlacementSaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing the local read state of {Count} message(s) failed ({ErrorType})")]
    public static partial void LocalReadFailed(ILogger logger, int count, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Marking the new messages as seen failed ({ErrorType})")]
    public static partial void AcknowledgeFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} new message(s) marked as seen")]
    public static partial void NewAcknowledged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Main window view state saved")]
    public static partial void ViewStateSaved(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Saving the main window view state failed ({ErrorType})")]
    public static partial void ViewStateSaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Changing the mark for deletion of {Count} message(s) failed ({ErrorType})")]
    public static partial void MarkFailed(ILogger logger, int count, string errorType);
}
