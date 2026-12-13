using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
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
/// language applies after a restart.
/// </summary>
internal sealed partial class SettingsViewModel : ObservableObject
{
    public const int MinConcurrentSyncs = 1;
    public const int MaxConcurrentSyncs = 16;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 3650;

    private readonly ConfigurationUpdater _configuration;
    private readonly ISyncCoordinator _sync;
    private readonly Action<GeneralSettings> _applyLive;
    private readonly ILogger _logger;
    private readonly Func<Task>? _openOAuthRegistrations;
    private GeneralSettings _loaded = new();

    public SettingsViewModel(
        ConfigurationUpdater configuration,
        ISyncCoordinator sync,
        Action<GeneralSettings> applyLive,
        ILogger<SettingsViewModel> logger,
        Func<Task>? openOAuthRegistrations = null)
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
        SelectedLanguage = LanguageOptions[0];
        SelectedTheme = ThemeOptions[0];
        SelectedOpenMode = OpenModeOptions[0];
        ErrorText = string.Empty;
    }

    /// <summary>Raised after a successful save; the view closes itself.</summary>
    public event EventHandler? Saved;

    public IReadOnlyList<Option<string?>> LanguageOptions { get; }

    public IReadOnlyList<Option<ThemePreference>> ThemeOptions { get; }

    public IReadOnlyList<Option<MessageOpenMode>> OpenModeOptions { get; }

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
        OnPropertyChanged(nameof(IsRestartRequired));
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
        };
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Validate() is { } error)
        {
            ErrorText = error;
            return;
        }

        ErrorText = string.Empty;
        GeneralSettings saved;
        try
        {
            saved = await _configuration.UpdateGeneralAsync(ApplyTo, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SettingsLog.SaveFailed(_logger, ex.GetType().Name);
            ErrorText = Strings.Settings_Error_SaveFailed;
            return;
        }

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
        Saved?.Invoke(this, EventArgs.Empty);
    }

    // The time picker can return values with seconds or beyond 24 h; keep hours and minutes of the day.
    private static TimeSpan Normalize(TimeSpan value) =>
        new(((value.Hours % 24) + 24) % 24, ((value.Minutes % 60) + 60) % 60, 0);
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
}
