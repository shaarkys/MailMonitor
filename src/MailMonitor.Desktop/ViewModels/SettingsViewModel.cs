using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Desktop.Localization;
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
        nameof(UpdateSourceText),
    ];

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
    private readonly AccountColorBrushes _previewBrushes = new();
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
        Func<Task>? openRules = null)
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

    /// <summary>Appearance: account navigation of the main window (side panel tree or account tabs).</summary>
    [ObservableProperty]
    public partial Option<NavigationLayout> SelectedNavigationLayout { get; set; }

    /// <summary>Updates: check for a new version automatically (stored only; this version never checks).</summary>
    [ObservableProperty]
    public partial bool CheckUpdatesAutomatically { get; set; }

    /// <summary>Updates: include pre-release versions (stored only).</summary>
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
        || (_updatesBaseline is { } updates && !Equals(ApplyUpdatesTo(_loadedUpdates), updates));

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
    public partial bool StartMinimized { get; set; }

    [ObservableProperty]
    public partial bool MinimizeToTray { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool NotificationsEnabled { get; set; }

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
        SelectedTrayCountMode = TrayCountModeOptions.FirstOrDefault(o => o.Value == general.TrayCountMode) ?? TrayCountModeOptions[0];
        SelectedDeleteMode = DeleteModeOptions.FirstOrDefault(o => o.Value == general.DeleteMode) ?? DeleteModeOptions[0];
        ConfirmMoveToTrash = general.ConfirmMoveToTrash;
        ConfirmPermanentDelete = general.ConfirmPermanentDelete;
        SelectedNavigationLayout = NavigationLayoutOptions.FirstOrDefault(o => o.Value == general.NavigationLayout) ?? NavigationLayoutOptions[0];
        _loadedNavigationLayout = SelectedNavigationLayout.Value;
        _loadedUpdates = configuration.Updates ?? new UpdateSettings();
        CheckUpdatesAutomatically = _loadedUpdates.CheckAutomatically;
        IncludePrereleaseUpdates = _loadedUpdates.IncludePrereleases;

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
            NotificationsEnabled = NotificationsEnabled,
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
    /// General settings were saved elsewhere while this window is open (View > Account tabs). Unless the user changed the
    /// layout here, the layout control and its baseline follow the saved value; other edits in the window stay as they are.
    /// </summary>
    internal void OnGeneralSettingsSavedElsewhere(GeneralSettings saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Saving settings failed ({ErrorType})")]
    public static partial void SaveFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Applying settings to the sync coordinator failed ({ErrorType})")]
    public static partial void ReloadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Opening the advanced OAuth registrations failed ({ErrorType})")]
    public static partial void OpenOAuthFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening the rules window from the settings failed ({ErrorType})")]
    public static partial void OpenRulesFailed(ILogger logger, string errorType);
}
