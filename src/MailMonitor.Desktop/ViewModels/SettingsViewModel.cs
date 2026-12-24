using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Platform;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Platform;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>A value with its localized label (combo boxes).</summary>
internal sealed record Option<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The general settings. Saving re-reads the configuration and replaces only the general
/// settings, so accounts changed meanwhile are kept. Theme and density apply immediately; the
/// language applies after a restart. Closing the window with unsaved edits asks first
/// (<see cref="ConfirmCloseAsync"/>); the Cancel button discards them explicitly.
/// </summary>
internal sealed partial class SettingsViewModel : ObservableObject
{
    /// <summary>Properties that are not settings: their changes never make the view model dirty.</summary>
    private static readonly HashSet<string> UntrackedProperties =
    [
        nameof(HasUnsavedChanges), nameof(ErrorText), nameof(HasError), nameof(IsRestartRequired), nameof(IsDarkTheme),
        nameof(PreviewRows), nameof(PreviewShowsStripe), nameof(PreviewShowsEdge), nameof(CanMarkReadOnServer),
        nameof(UpdateSourceText), nameof(PopupSecondsOptions), nameof(CanChoosePopupSeconds), nameof(CanTestNotification),
        nameof(CanFollowSystemDoNotDisturb), nameof(CanShowSummaryAfterwards), nameof(CanChooseSound),
        nameof(CanChangeAutoStart), nameof(AutoStartNote), nameof(HasAutoStartNote),
        nameof(AutoStartsMinimized), nameof(CanChooseAutoStartMinimized), nameof(ShowAutoStartMinimizedNote),
    ];

    private static readonly int[] PopupSecondsChoices = [5, 10, 20, 30];

    public const int MinConcurrentSyncs = 1;
    public const int MaxConcurrentSyncs = 16;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 3650;

    private readonly ConfigurationUpdater _configuration;
    private readonly ISyncCoordinator _sync;
    private readonly Action<GeneralSettings> _applyLive;
    private readonly ILogger _logger;
    private readonly Func<Task>? _openOAuthRegistrations;
    private readonly Func<Task>? _openRules;
    private readonly IDialogService? _dialogs;
    private readonly IAutoStartService? _autoStart;
    private readonly INotificationTester? _notificationTester;
    private readonly AccountColorBrushes _previewBrushes = new();

    /// <summary>The autostart options as read from the operating system (what the controls showed before any edit).</summary>
    private (bool Enabled, bool Minimized) _autoStartBaseline;

    /// <summary>The user's autostart choice after it was applied, until the configuration is saved; null = keep the stored value.</summary>
    private bool? _autoStartToStore;
    private GeneralSettings _loaded = new();
    private GeneralSettings? _baseline;
    private UpdateSettings _loadedUpdates = new();
    private UpdateSettings? _updatesBaseline;

    /// <summary>
    /// The navigation layout last loaded or saved (or changed by View > Account tabs while the window is open). The layout
    /// is written back only when the user picked another one here, so a stale value never reverts the View menu's choice.
    /// </summary>
    private NavigationLayout _loadedNavigationLayout;

    public SettingsViewModel(
        ConfigurationUpdater configuration,
        ISyncCoordinator sync,
        Action<GeneralSettings> applyLive,
        ILogger<SettingsViewModel> logger,
        Func<Task>? openOAuthRegistrations = null,
        IDialogService? dialogs = null,
        Func<Task>? openRules = null,
        IAutoStartService? autoStart = null,
        INotificationTester? notificationTester = null,
        ISystemDoNotDisturb? systemDoNotDisturb = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(sync);
        ArgumentNullException.ThrowIfNull(applyLive);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _sync = sync;
        _applyLive = applyLive;
        _logger = logger;
        _openOAuthRegistrations = openOAuthRegistrations;
        _dialogs = dialogs;
        _openRules = openRules;
        _autoStart = autoStart;
        _notificationTester = notificationTester;
        IsSystemDoNotDisturbSupported = systemDoNotDisturb is { IsSupported: true };

        LanguageOptions =
        [
            new Option<string?>(null, Strings.Settings_Language_System),
            new Option<string?>(UiCulture.English, "English"),
            new Option<string?>(UiCulture.Czech, "Čeština"),
        ];
        ThemeOptions =
        [
            new Option<ThemePreference>(ThemePreference.System, Strings.Settings_Theme_System),
            new Option<ThemePreference>(ThemePreference.Light, Strings.Settings_Theme_Light),
            new Option<ThemePreference>(ThemePreference.Dark, Strings.Settings_Theme_Dark),
        ];
        OpenModeOptions =
        [
            new Option<MessageOpenMode>(MessageOpenMode.DoubleClickOpensWindow, Strings.Settings_OpenMode_DoubleClick),
            new Option<MessageOpenMode>(MessageOpenMode.SingleClickOpensWindow, Strings.Settings_OpenMode_SingleClick),
            new Option<MessageOpenMode>(MessageOpenMode.PreviewPaneOnly, Strings.Settings_OpenMode_PreviewOnly),
        ];
        AccountColorStyleOptions =
        [
            new Option<MessageListAccountColorStyle>(MessageListAccountColorStyle.Stripe, Strings.Settings_AccountColorStyle_Stripe),
            new Option<MessageListAccountColorStyle>(MessageListAccountColorStyle.RowTint, Strings.Settings_AccountColorStyle_RowTint),
            new Option<MessageListAccountColorStyle>(MessageListAccountColorStyle.LeftBorder, Strings.Settings_AccountColorStyle_LeftBorder),
            new Option<MessageListAccountColorStyle>(MessageListAccountColorStyle.None, Strings.Settings_AccountColorStyle_None),
        ];
        MarkReadOnViewOptions =
        [
            new Option<MarkReadOnViewMode>(MarkReadOnViewMode.PreviewAndWindow, Strings.Settings_MarkReadOnView_PreviewAndWindow),
            new Option<MarkReadOnViewMode>(MarkReadOnViewMode.MessageWindow, Strings.Settings_MarkReadOnView_MessageWindow),
            new Option<MarkReadOnViewMode>(MarkReadOnViewMode.Never, Strings.Settings_MarkReadOnView_Never),
        ];
        TrayCountModeOptions =
        [
            new Option<TrayCountMode>(TrayCountMode.New, Strings.Settings_TrayCount_New),
            new Option<TrayCountMode>(TrayCountMode.Unread, Strings.Settings_TrayCount_Unread),
            new Option<TrayCountMode>(TrayCountMode.NewAndUnread, Strings.Settings_TrayCount_NewAndUnread),
            new Option<TrayCountMode>(TrayCountMode.None, Strings.Settings_TrayCount_None),
        ];
        DeleteModeOptions =
        [
            new Option<DeleteMode>(DeleteMode.Immediate, Strings.Settings_DeleteMode_Immediate),
            new Option<DeleteMode>(DeleteMode.MarkForDeletion, Strings.Settings_DeleteMode_Mark),
        ];
        NavigationLayoutOptions =
        [
            new Option<NavigationLayout>(NavigationLayout.SidePanel, Strings.Settings_NavigationLayout_SidePanel),
            new Option<NavigationLayout>(NavigationLayout.Tabs, Strings.Settings_NavigationLayout_Tabs),
        ];
        NotificationPopupOptions =
        [
            new Option<NotificationPopupMode>(NotificationPopupMode.Desktop, Strings.Settings_NotificationPopup_Desktop),
            new Option<NotificationPopupMode>(NotificationPopupMode.InWindow, Strings.Settings_NotificationPopup_InWindow),
            new Option<NotificationPopupMode>(NotificationPopupMode.None, Strings.Settings_NotificationPopup_None),
        ];
        SelectedNotificationPopup = NotificationPopupOptions[0];
        NotificationSoundOptions = SoundOptions.General();
        SelectedSound = NotificationSoundOptions[0];
        PopupSecondsOptions = BuildPopupSecondsOptions(PopupSecondsChoices[1]);
        SelectedPopupSeconds = PopupSecondsOptions[1];
        AutoStartNote = string.Empty;
        SelectedNavigationLayout = NavigationLayoutOptions[0];
        SelectedDeleteMode = DeleteModeOptions[0];
        ConfirmMoveToTrash = true;
        ConfirmPermanentDelete = true;
        SelectedLanguage = LanguageOptions[0];
        SelectedMarkReadOnView = MarkReadOnViewOptions[0];
        SelectedTrayCountMode = TrayCountModeOptions[0];
        SelectedTheme = ThemeOptions[0];
        SelectedOpenMode = OpenModeOptions[0];
        SelectedAccountColorStyle = AccountColorStyleOptions[0];
        ErrorText = string.Empty;
        PreviewRows = BuildPreviewRows();
    }

    /// <summary>Raised after a successful save; the view closes itself.</summary>
    public event EventHandler? Saved;

    public IReadOnlyList<Option<string?>> LanguageOptions { get; }

    public IReadOnlyList<Option<ThemePreference>> ThemeOptions { get; }

    public IReadOnlyList<Option<MessageOpenMode>> OpenModeOptions { get; }

    public IReadOnlyList<Option<MessageListAccountColorStyle>> AccountColorStyleOptions { get; }

    public IReadOnlyList<Option<MarkReadOnViewMode>> MarkReadOnViewOptions { get; }

    public IReadOnlyList<Option<TrayCountMode>> TrayCountModeOptions { get; }

    public IReadOnlyList<Option<DeleteMode>> DeleteModeOptions { get; }

    public IReadOnlyList<Option<NavigationLayout>> NavigationLayoutOptions { get; }

    public IReadOnlyList<Option<NotificationPopupMode>> NotificationPopupOptions { get; }

    /// <summary>Notifications: where new mail is announced.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoosePopupSeconds), nameof(CanTestNotification),
        nameof(CanFollowSystemDoNotDisturb), nameof(CanShowSummaryAfterwards))]
    [NotifyCanExecuteChangedFor(nameof(TestNotificationCommand))]
    public partial Option<NotificationPopupMode> SelectedNotificationPopup { get; set; }

    /// <summary>The display times; a different value from the configuration file is listed too.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Option<int>> PopupSecondsOptions { get; private set; }

    /// <summary>Notifications: how long the desktop popup stays; 0 = until closed.</summary>
    [ObservableProperty]
    public partial Option<int> SelectedPopupSeconds { get; set; }

    public bool CanChoosePopupSeconds => NotificationsEnabled && SelectedNotificationPopup?.Value == NotificationPopupMode.Desktop;

    /// <summary>This system can report its own do not disturb state.</summary>
    public bool IsSystemDoNotDisturbSupported { get; }

    public bool CanFollowSystemDoNotDisturb => NotificationsEnabled && IsSystemDoNotDisturbSupported;

    /// <summary>There is something to summarize: at least one of the two reasons to hold the popup back applies.</summary>
    public bool CanShowSummaryAfterwards =>
        CanChoosePopupSeconds && (PopupRespectsFullScreen || (IsSystemDoNotDisturbSupported && PopupRespectsSystemDoNotDisturb));

    /// <summary>Notifications: no popup over full-screen applications and presentations.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowSummaryAfterwards))]
    public partial bool PopupRespectsFullScreen { get; set; }

    /// <summary>Notifications: no popup while the system's do not disturb is on. The stored value is kept where it is not supported.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowSummaryAfterwards))]
    public partial bool PopupRespectsSystemDoNotDisturb { get; set; }

    /// <summary>Notifications: one popup afterwards for what was held back.</summary>
    [ObservableProperty]
    public partial bool PopupSummaryAfterwards { get; set; }

    public bool CanTestNotification =>
        _notificationTester is not null && NotificationsEnabled && SelectedNotificationPopup?.Value is not (null or NotificationPopupMode.None);

    /// <summary>Shows a sample with the values chosen here, saved or not.</summary>
    [RelayCommand(CanExecute = nameof(CanTestNotification))]
    private void TestNotification() =>
        _notificationTester?.ShowTest(SelectedNotificationPopup.Value, SelectedPopupSeconds?.Value ?? PopupSecondsChoices[1], HideNotificationDetails);

    public IReadOnlyList<Option<string?>> NotificationSoundOptions { get; }

    /// <summary>Notifications: the sound for new mail.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlaySoundCommand))]
    public partial Option<string?> SelectedSound { get; set; }

    public bool CanChooseSound => NotificationsEnabled && _notificationTester is not { SupportsSound: false };

    private bool CanPlaySound => CanChooseSound && _notificationTester is not null && !string.IsNullOrEmpty(SelectedSound?.Value);

    /// <summary>Plays the chosen (also unsaved) sound.</summary>
    [RelayCommand(CanExecute = nameof(CanPlaySound))]
    private void PlaySound() => _notificationTester?.PlaySound(SelectedSound.Value!);

    private static Option<int>[] BuildPopupSecondsOptions(int current) =>
    [
        .. PopupSecondsChoices.Append(current).Where(s => s > 0).Distinct().Order()
            .Select(s => new Option<int>(s, UiCulture.FormatCount(nameof(Strings.Settings_PopupSeconds_One)[..^4], s))),
        new Option<int>(0, Strings.Settings_PopupSeconds_UntilClosed),
    ];

    // ----- Autostart ------------------------------------------------------------------------

    /// <summary>False hides the autostart options.</summary>
    public bool IsAutoStartSupported => _autoStart is { IsSupported: true };

    /// <summary>False while the real state is unknown (it could not be read).</summary>
    [ObservableProperty]
    public partial bool CanChangeAutoStart { get; private set; }

    /// <summary>Start when the user signs in. Shows the real registration, not a remembered setting; applied by Save.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseAutoStartMinimized), nameof(ShowAutoStartMinimizedNote))]
    public partial bool StartWithSystem { get; set; }

    /// <summary>The autostart command starts the application in the tray.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoStartsMinimized))]
    public partial bool StartWithSystemMinimized { get; set; }

    /// <summary>
    /// How an automatic start really behaves: "Start minimized" applies to every start, so it overrides the autostart
    /// option, which is then shown checked and locked. The own choice is kept and used again when the general one is off.
    /// </summary>
    public bool AutoStartsMinimized
    {
        get => StartMinimized || StartWithSystemMinimized;
        set
        {
            if (!StartMinimized)
            {
                StartWithSystemMinimized = value;
            }
        }
    }

    public bool CanChooseAutoStartMinimized => StartWithSystem && !StartMinimized;

    public bool ShowAutoStartMinimizedNote => StartWithSystem && StartMinimized;

    /// <summary>Why autostart does not work as the checkbox suggests, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutoStartNote))]
    public partial string AutoStartNote { get; private set; }

    public bool HasAutoStartNote => AutoStartNote.Length > 0;

    private bool AutoStartEdited =>
        CanChangeAutoStart
        && (StartWithSystem != _autoStartBaseline.Enabled || (StartWithSystem && StartWithSystemMinimized != _autoStartBaseline.Minimized));

    private async Task ReadAutoStartAsync(CancellationToken cancellationToken)
    {
        if (_autoStart is not { IsSupported: true } autoStart)
        {
            return;
        }

        try
        {
            ShowAutoStart(await autoStart.GetStatusAsync(cancellationToken).ConfigureAwait(true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            SettingsLog.AutoStartReadFailed(_logger, ex.GetType().Name);
            CanChangeAutoStart = false;
            AutoStartNote = Strings.Settings_AutoStart_ReadFailed;
        }
    }

    private void ShowAutoStart(AutoStartStatus status)
    {
        var registered = status.State is AutoStartState.On or AutoStartState.DisabledBySystem;
        CanChangeAutoStart = true;
        StartWithSystem = registered;
        StartWithSystemMinimized = !registered || status.StartsMinimized;
        _autoStartBaseline = (StartWithSystem, StartWithSystemMinimized);
        AutoStartNote = status.State switch
        {
            AutoStartState.DisabledBySystem => Strings.Settings_AutoStart_DisabledBySystem,
            AutoStartState.OtherExecutable => UiCulture.Format(Strings.Settings_AutoStart_OtherCopy, status.RegisteredExecutable),
            _ => string.Empty,
        };
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>Applies an edited autostart option. False (with an error text, controls showing the real state) when it failed.</summary>
    private async Task<bool> ApplyAutoStartAsync()
    {
        if (_autoStart is not { IsSupported: true } autoStart || !AutoStartEdited)
        {
            return true;
        }

        var enable = StartWithSystem;
        try
        {
            var status = await autoStart.SetEnabledAsync(enable, StartWithSystemMinimized, CancellationToken.None).ConfigureAwait(true);
            ShowAutoStart(status);
            if (StartWithSystem == enable)
            {
                _autoStartToStore = enable;
                return true;
            }

            SettingsLog.AutoStartFailed(_logger, status.State.ToString());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.AutoStartFailed(_logger, ex.GetType().Name);
            await ReadAutoStartAsync(CancellationToken.None).ConfigureAwait(true);
        }

        ErrorText = Strings.Settings_AutoStart_ChangeFailed;
        return false;
    }

    /// <summary>Appearance: account navigation of the main window (side panel tree or account tabs).</summary>
    [ObservableProperty]
    public partial Option<NavigationLayout> SelectedNavigationLayout { get; set; }

    /// <summary>Updates: check for a new version once a day.</summary>
    [ObservableProperty]
    public partial bool CheckUpdatesAutomatically { get; set; }

    /// <summary>Updates: include pre-release versions.</summary>
    [ObservableProperty]
    public partial bool IncludePrereleaseUpdates { get; set; }

    /// <summary>Updates: the (fixed) update source, shown read-only.</summary>
    public string UpdateSourceText { get; } = Strings.Updates_Source_GitHubReleases;

    /// <summary>Deleting: what the Delete key and the Trash button do (move to the Trash now, or mark for deletion).</summary>
    [ObservableProperty]
    public partial Option<DeleteMode> SelectedDeleteMode { get; set; }

    /// <summary>Deleting: ask before moving messages to the Trash (also for "Delete marked").</summary>
    [ObservableProperty]
    public partial bool ConfirmMoveToTrash { get; set; }

    /// <summary>Deleting: ask before deleting messages permanently.</summary>
    [ObservableProperty]
    public partial bool ConfirmPermanentDelete { get; set; }

    /// <summary>Reading: when viewing a message marks it read in this application.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMarkReadOnServer))]
    public partial Option<MarkReadOnViewMode> SelectedMarkReadOnView { get; set; }

    /// <summary>Reading: viewing also marks the message read on the server (where the account allows it).</summary>
    [ObservableProperty]
    public partial bool MarkReadOnServerOnView { get; set; }

    /// <summary>The server option only matters when viewing marks messages read at all.</summary>
    public bool CanMarkReadOnServer => SelectedMarkReadOnView?.Value is not MarkReadOnViewMode.Never;

    /// <summary>Notifications: the count shown on the tray icon.</summary>
    [ObservableProperty]
    public partial Option<TrayCountMode> SelectedTrayCountMode { get; set; }

    /// <summary>Appearance: how the account colour marks rows in lists that mix accounts.</summary>
    [ObservableProperty]
    public partial Option<MessageListAccountColorStyle> SelectedAccountColorStyle { get; set; }

    /// <summary>The effective theme is dark (set by the view; the preview tints differ per theme).</summary>
    [ObservableProperty]
    public partial bool IsDarkTheme { get; set; }

    /// <summary>Sample rows that show the selected account-colour style live.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AccountColorPreviewRow> PreviewRows { get; private set; }

    /// <summary>The selected style shows the colour bar in the Account column.</summary>
    public bool PreviewShowsStripe => SelectedAccountColorStyle.Value is MessageListAccountColorStyle.Stripe or MessageListAccountColorStyle.RowTint;

    /// <summary>The selected style shows a coloured left edge.</summary>
    public bool PreviewShowsEdge => SelectedAccountColorStyle.Value == MessageListAccountColorStyle.LeftBorder;

    partial void OnSelectedAccountColorStyleChanged(Option<MessageListAccountColorStyle> value)
    {
        PreviewRows = BuildPreviewRows();
        OnPropertyChanged(nameof(PreviewShowsStripe));
        OnPropertyChanged(nameof(PreviewShowsEdge));
    }

    partial void OnIsDarkThemeChanged(bool value) => PreviewRows = BuildPreviewRows();

    private AccountColorPreviewRow[] BuildPreviewRows()
    {
        var appearance = new MessageListAppearance(SelectedAccountColorStyle?.Value ?? MessageListAccountColorStyle.Stripe, IsDarkTheme);
        return
        [
            AccountColorPreviewRow.Create(Strings.Settings_Preview_AccountPersonal, Strings.Settings_Preview_Subject1, AccountColorPalette.Colors[0], appearance, _previewBrushes),
            AccountColorPreviewRow.Create(Strings.Settings_Preview_AccountWork, Strings.Settings_Preview_Subject2, AccountColorPalette.Colors[1], appearance, _previewBrushes),
            AccountColorPreviewRow.Create(Strings.Settings_Preview_AccountPersonal, Strings.Settings_Preview_Subject3, AccountColorPalette.Colors[0], appearance, _previewBrushes),
        ];
    }

    /// <summary>Some setting differs from the loaded configuration.</summary>
    public bool HasUnsavedChanges =>
        (_baseline is { } baseline && !Equals(ApplyTo(_loaded), baseline))
        || (_updatesBaseline is { } updates && !Equals(ApplyUpdatesTo(_loadedUpdates), updates))
        || AutoStartEdited;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && !UntrackedProperties.Contains(name))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(HasUnsavedChanges)));
        }
    }

    /// <summary>
    /// Asks what happens to unsaved settings before the window closes: Save (validated like the Save button; on failure
    /// the window stays), Don't save, or Cancel. True when the window may close.
    /// </summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges || _dialogs is null)
        {
            return true;
        }

        var choice = await _dialogs.AskUnsavedChangesAsync(Strings.Unsaved_Title, Strings.Settings_UnsavedMessage).ConfigureAwait(true);
        return choice switch
        {
            UnsavedChangesChoice.Save => await SaveCoreAsync(raiseSaved: false).ConfigureAwait(true),
            UnsavedChangesChoice.Discard => true,
            _ => false,
        };
    }

    /// <summary>Reading: how a message opens from the list (a window on double-click, on single click, or the preview pane only).</summary>
    [ObservableProperty]
    public partial Option<MessageOpenMode> SelectedOpenMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRestartRequired))]
    public partial Option<string?> SelectedLanguage { get; set; }

    public bool IsRestartRequired => !string.Equals(SelectedLanguage?.Value, _loaded.Language, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    public partial Option<ThemePreference> SelectedTheme { get; set; }

    [ObservableProperty]
    public partial bool CompactMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoStartsMinimized), nameof(CanChooseAutoStartMinimized), nameof(ShowAutoStartMinimizedNote))]
    public partial bool StartMinimized { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTray { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoosePopupSeconds), nameof(CanTestNotification),
        nameof(CanFollowSystemDoNotDisturb), nameof(CanShowSummaryAfterwards), nameof(CanChooseSound))]
    [NotifyCanExecuteChangedFor(nameof(TestNotificationCommand), nameof(PlaySoundCommand))]
    public partial bool NotificationsEnabled { get; set; }

    /// <summary>Reading: ask before opening a link without a warning (a link with a warning always asks).</summary>
    [ObservableProperty]
    public partial bool ConfirmOpenLinks { get; set; }

    /// <summary>Reading: show messages formatted (the same choice as the switch in the preview).</summary>
    [ObservableProperty]
    public partial bool ShowFormattedMessages { get; set; }

    /// <summary>Only has an effect together with <see cref="ShowFormattedMessages"/>.</summary>
    [ObservableProperty]
    public partial bool LoadRemotePictures { get; set; }

    [ObservableProperty]
    public partial bool HideNotificationDetails { get; set; }

    [ObservableProperty]
    public partial bool NotifyOnInitialSync { get; set; }

    [ObservableProperty]
    public partial bool DoNotDisturbEnabled { get; set; }

    [ObservableProperty]
    public partial TimeSpan? DoNotDisturbFrom { get; set; }

    [ObservableProperty]
    public partial TimeSpan? DoNotDisturbUntil { get; set; }

    [ObservableProperty]
    public partial decimal? MaxConcurrentSyncsValue { get; set; }

    [ObservableProperty]
    public partial decimal? CacheRetentionDays { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; }

    public bool HasError => ErrorText.Length > 0;

    /// <summary>True when the "Advanced: OAuth registrations" window can be opened from here.</summary>
    public bool CanOpenOAuthRegistrations => _openOAuthRegistrations is not null;

    /// <summary>Opens the advanced OAuth registrations window; its changes are saved there and apply immediately.</summary>
    [RelayCommand]
    private async Task OpenOAuthRegistrationsAsync()
    {
        if (_openOAuthRegistrations is null)
        {
            return;
        }

        try
        {
            await _openOAuthRegistrations().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.OpenOAuthFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.OAuthSettings_Error_Open;
        }
    }

    /// <summary>True when the rules window can be opened from here.</summary>
    public bool CanOpenRules => _openRules is not null;

    /// <summary>Opens the rules window (rules are saved there).</summary>
    [RelayCommand]
    private async Task OpenRulesAsync()
    {
        if (_openRules is null)
        {
            return;
        }

        try
        {
            await _openRules().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.OpenRulesFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Settings_RulesOpenFailed;
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configuration.LoadAsync(cancellationToken).ConfigureAwait(true);
        _loaded = configuration.General;
        var general = _loaded;
        SelectedLanguage = LanguageOptions.FirstOrDefault(o => string.Equals(o.Value, general.Language, StringComparison.OrdinalIgnoreCase))
            ?? LanguageOptions[0];
        SelectedTheme = ThemeOptions.FirstOrDefault(o => o.Value == general.Theme) ?? ThemeOptions[0];
        SelectedOpenMode = OpenModeOptions.FirstOrDefault(o => o.Value == general.MessageOpenMode) ?? OpenModeOptions[0];
        CompactMode = general.CompactMode;
        StartMinimized = general.StartMinimized;
        MinimizeToTray = general.MinimizeToTray;
        CloseToTray = general.CloseToTray;
        NotificationsEnabled = general.NotificationsEnabled;
        SelectedNotificationPopup = NotificationPopupOptions.FirstOrDefault(o => o.Value == general.NotificationPopup) ?? NotificationPopupOptions[0];
        SelectedSound = SoundOptions.Find(NotificationSoundOptions, general.DefaultSoundName);
        PopupSecondsOptions = BuildPopupSecondsOptions(general.NotificationPopupSeconds);
        SelectedPopupSeconds = PopupSecondsOptions.First(o => o.Value == Math.Max(0, general.NotificationPopupSeconds));
        PopupRespectsFullScreen = general.NotificationPopupRespectsFullScreen;
        PopupRespectsSystemDoNotDisturb = general.NotificationPopupRespectsSystemDoNotDisturb;
        PopupSummaryAfterwards = general.NotificationPopupSummaryAfterwards;
        HideNotificationDetails = general.HideNotificationDetails;
        NotifyOnInitialSync = general.NotifyOnInitialSync;
        DoNotDisturbEnabled = general.DoNotDisturbFrom is not null && general.DoNotDisturbUntil is not null;
        DoNotDisturbFrom = general.DoNotDisturbFrom?.ToTimeSpan() ?? new TimeSpan(22, 0, 0);
        DoNotDisturbUntil = general.DoNotDisturbUntil?.ToTimeSpan() ?? new TimeSpan(7, 0, 0);
        MaxConcurrentSyncsValue = general.MaxConcurrentSyncs;
        CacheRetentionDays = general.CacheRetentionDays;
        SelectedAccountColorStyle = AccountColorStyleOptions.FirstOrDefault(o => o.Value == general.AccountColorStyle) ?? AccountColorStyleOptions[0];
        SelectedMarkReadOnView = MarkReadOnViewOptions.FirstOrDefault(o => o.Value == general.MarkReadOnView) ?? MarkReadOnViewOptions[0];
        MarkReadOnServerOnView = general.MarkReadOnServerOnView;
        ConfirmOpenLinks = general.ConfirmOpenLinks;
        ShowFormattedMessages = general.ShowFormattedMessages;
        LoadRemotePictures = general.LoadRemotePictures;
        SelectedTrayCountMode = TrayCountModeOptions.FirstOrDefault(o => o.Value == general.TrayCountMode) ?? TrayCountModeOptions[0];
        SelectedDeleteMode = DeleteModeOptions.FirstOrDefault(o => o.Value == general.DeleteMode) ?? DeleteModeOptions[0];
        ConfirmMoveToTrash = general.ConfirmMoveToTrash;
        ConfirmPermanentDelete = general.ConfirmPermanentDelete;
        SelectedNavigationLayout = NavigationLayoutOptions.FirstOrDefault(o => o.Value == general.NavigationLayout) ?? NavigationLayoutOptions[0];
        _loadedNavigationLayout = SelectedNavigationLayout.Value;
        _loadedUpdates = configuration.Updates ?? new UpdateSettings();
        CheckUpdatesAutomatically = _loadedUpdates.CheckAutomatically;
        IncludePrereleaseUpdates = _loadedUpdates.IncludePrereleases;

        await ReadAutoStartAsync(cancellationToken).ConfigureAwait(true);

        // What the controls show right after loading; edits are compared against it.
        _baseline = ApplyTo(_loaded);
        _updatesBaseline = ApplyUpdatesTo(_loadedUpdates);
        OnPropertyChanged(nameof(IsRestartRequired));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>Returns the localized validation error, or null when the input is valid.</summary>
    internal string? Validate()
    {
        if (MaxConcurrentSyncsValue is not { } syncs || syncs != decimal.Truncate(syncs) || syncs < MinConcurrentSyncs || syncs > MaxConcurrentSyncs)
        {
            return UiCulture.Format(Strings.Settings_Error_ConcurrentSyncs, MinConcurrentSyncs, MaxConcurrentSyncs);
        }

        if (CacheRetentionDays is not { } days || days != decimal.Truncate(days) || days < MinRetentionDays || days > MaxRetentionDays)
        {
            return UiCulture.Format(Strings.Settings_Error_Retention, MinRetentionDays, MaxRetentionDays);
        }

        if (DoNotDisturbEnabled)
        {
            if (DoNotDisturbFrom is not { } from || DoNotDisturbUntil is not { } until)
            {
                return Strings.Settings_Error_DndMissing;
            }

            if (from == until)
            {
                return Strings.Settings_Error_DndEqual;
            }
        }

        return null;
    }

    internal GeneralSettings ApplyTo(GeneralSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with
        {
            Language = SelectedLanguage?.Value,
            Theme = SelectedTheme?.Value ?? ThemePreference.System,
            CompactMode = CompactMode,
            StartMinimized = StartMinimized,
            MinimizeToTray = MinimizeToTray,
            CloseToTray = CloseToTray,
            StartWithOperatingSystem = _autoStartToStore ?? current.StartWithOperatingSystem,
            NotificationsEnabled = NotificationsEnabled,
            NotificationPopup = SelectedNotificationPopup?.Value ?? NotificationPopupMode.Desktop,
            NotificationPopupSeconds = SelectedPopupSeconds?.Value ?? current.NotificationPopupSeconds,
            DefaultSoundName = SelectedSound?.Value,
            NotificationPopupRespectsFullScreen = PopupRespectsFullScreen,
            NotificationPopupRespectsSystemDoNotDisturb = PopupRespectsSystemDoNotDisturb,
            NotificationPopupSummaryAfterwards = PopupSummaryAfterwards,
            HideNotificationDetails = HideNotificationDetails,
            NotifyOnInitialSync = NotifyOnInitialSync,
            DoNotDisturbFrom = DoNotDisturbEnabled && DoNotDisturbFrom is { } from ? TimeOnly.FromTimeSpan(Normalize(from)) : null,
            DoNotDisturbUntil = DoNotDisturbEnabled && DoNotDisturbUntil is { } until ? TimeOnly.FromTimeSpan(Normalize(until)) : null,
            MaxConcurrentSyncs = (int)(MaxConcurrentSyncsValue ?? current.MaxConcurrentSyncs),
            CacheRetentionDays = (int)(CacheRetentionDays ?? current.CacheRetentionDays),
            MessageOpenMode = SelectedOpenMode?.Value ?? MessageOpenMode.DoubleClickOpensWindow,
            AccountColorStyle = SelectedAccountColorStyle?.Value ?? MessageListAccountColorStyle.Stripe,
            MarkReadOnView = SelectedMarkReadOnView?.Value ?? MarkReadOnViewMode.PreviewAndWindow,
            MarkReadOnServerOnView = MarkReadOnServerOnView,
            ConfirmOpenLinks = ConfirmOpenLinks,
            ShowFormattedMessages = ShowFormattedMessages,
            LoadRemotePictures = LoadRemotePictures,
            TrayCountMode = SelectedTrayCountMode?.Value ?? TrayCountMode.New,
            DeleteMode = SelectedDeleteMode?.Value ?? DeleteMode.Immediate,
            ConfirmMoveToTrash = ConfirmMoveToTrash,
            ConfirmPermanentDelete = ConfirmPermanentDelete,
            NavigationLayout = SelectedNavigationLayout?.Value is { } layout && layout != _loadedNavigationLayout
                ? layout
                : current.NavigationLayout,
        };
    }

    /// <summary>
    /// General settings were saved elsewhere while this window is open (View > Account tabs, the check box of the link
    /// question). Unless the user changed the same setting here, the control and its baseline follow the saved value; other edits in the window stay as they are.
    /// </summary>
    internal void OnGeneralSettingsSavedElsewhere(GeneralSettings saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (_baseline is { } links && ConfirmOpenLinks == links.ConfirmOpenLinks)
        {
            _loaded = _loaded with { ConfirmOpenLinks = saved.ConfirmOpenLinks };
            _baseline = links with { ConfirmOpenLinks = saved.ConfirmOpenLinks };
            ConfirmOpenLinks = saved.ConfirmOpenLinks;
        }

        if (_baseline is { } formatted && ShowFormattedMessages == formatted.ShowFormattedMessages)
        {
            _loaded = _loaded with { ShowFormattedMessages = saved.ShowFormattedMessages };
            _baseline = formatted with { ShowFormattedMessages = saved.ShowFormattedMessages };
            ShowFormattedMessages = saved.ShowFormattedMessages;
        }

        if (SelectedNavigationLayout?.Value is { } shown && shown != _loadedNavigationLayout)
        {
            return;
        }

        if (NavigationLayoutOptions.FirstOrDefault(o => o.Value == saved.NavigationLayout) is not { } option)
        {
            return;
        }

        _loadedNavigationLayout = option.Value;
        _loaded = _loaded with { NavigationLayout = option.Value };
        if (_baseline is { } baseline)
        {
            _baseline = baseline with { NavigationLayout = option.Value };
        }

        SelectedNavigationLayout = option;
    }

    /// <summary>The update preferences as edited; the source is always GitHub releases.</summary>
    internal UpdateSettings ApplyUpdatesTo(UpdateSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with
        {
            CheckAutomatically = CheckUpdatesAutomatically,
            IncludePrereleases = IncludePrereleaseUpdates,
            Source = UpdateSettings.GitHubReleasesSource,
        };
    }

    [RelayCommand]
    private async Task SaveAsync() => await SaveCoreAsync(raiseSaved: true).ConfigureAwait(true);

    /// <summary>Validates and saves; true when saved. <paramref name="raiseSaved"/> false: the caller closes the window itself.</summary>
    private async Task<bool> SaveCoreAsync(bool raiseSaved)
    {
        if (Validate() is { } error)
        {
            ErrorText = error;
            return false;
        }

        ErrorText = string.Empty;
        var autoStartChanged = AutoStartEdited;
        if (!await ApplyAutoStartAsync().ConfigureAwait(true))
        {
            return false;
        }

        GeneralSettings saved;
        UpdateSettings savedUpdates;
        try
        {
            (saved, savedUpdates) = await _configuration.UpdateGeneralAndUpdatesAsync(ApplyTo, ApplyUpdatesTo, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Settings_Error_SaveFailed;
            return false;
        }

        _autoStartToStore = null;
        _loaded = saved;
        _loadedNavigationLayout = saved.NavigationLayout;
        _baseline = ApplyTo(saved);
        _loadedUpdates = savedUpdates;
        _updatesBaseline = ApplyUpdatesTo(savedUpdates);
        OnPropertyChanged(nameof(HasUnsavedChanges));
        _applyLive(saved);
        try
        {
            // Picks up the new concurrency limit.
            await _sync.ReloadAccountsAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.ReloadFailed(_logger, ex.GetType().Name);
        }

        SettingsLog.Saved(_logger);
        if (autoStartChanged && StartWithSystem && HasAutoStartNote)
        {
            // Everything is saved, but Windows keeps the entry turned off: the window stays open and says so.
            ErrorText = AutoStartNote;
            return false;
        }

        if (raiseSaved)
        {
            Saved?.Invoke(this, EventArgs.Empty);
        }

        return true;
    }

    // The time picker can return values with seconds or beyond 24 h; keep hours and minutes of the day.
    private static TimeSpan Normalize(TimeSpan value) =>
        new(((value.Hours % 24) + 24) % 24, ((value.Minutes % 60) + 60) % 60, 0);
}

/// <summary>One sample row of the account-colour preview in Settings > Appearance, styled like the message list.</summary>
internal sealed record AccountColorPreviewRow(
    string AccountName,
    string Subject,
    IBrush AccountBrush,
    IBrush? RowBackground,
    IBrush? EdgeBrush,
    Avalonia.Thickness EdgeThickness,
    bool ShowStripe)
{
    public static AccountColorPreviewRow Create(
        string accountName,
        string subject,
        string color,
        MessageListAppearance appearance,
        AccountColorBrushes brushes)
    {
        ArgumentNullException.ThrowIfNull(brushes);
        var parsed = AccountColorBrushes.Parse(color) ?? Colors.Gray;
        var style = MessageListAppearance.Normalize(appearance.Style);
        var edge = style == MessageListAccountColorStyle.LeftBorder;
        return new AccountColorPreviewRow(
            accountName,
            subject,
            brushes.Solid(parsed),
            style == MessageListAccountColorStyle.RowTint ? brushes.Tint(parsed, appearance.IsDarkTheme) : null,
            edge ? brushes.Solid(parsed) : null,
            edge ? new Avalonia.Thickness(3, 0, 0, 0) : default,
            style is MessageListAccountColorStyle.Stripe or MessageListAccountColorStyle.RowTint);
    }
}

internal static partial class SettingsLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "General settings saved")]
    public static partial void Saved(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the autostart state failed ({ErrorType})")]
    public static partial void AutoStartReadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Changing autostart failed ({Reason})")]
    public static partial void AutoStartFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Saving settings failed ({ErrorType})")]
    public static partial void SaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Applying settings to the sync coordinator failed ({ErrorType})")]
    public static partial void ReloadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Opening the advanced OAuth registrations failed ({ErrorType})")]
    public static partial void OpenOAuthFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening the rules window from the settings failed ({ErrorType})")]
    public static partial void OpenRulesFailed(ILogger logger, string errorType);
}
