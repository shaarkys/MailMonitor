using System.Text.Json.Serialization;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Rules;

namespace MailMonitor.Core.Configuration;

public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>
/// Enum converter for configuration enums declared with a type-level <see cref="JsonConverterAttribute"/>: member names
/// only, integers rejected, exactly like the configuration store's own enum converters (an undefined numeric value can
/// never be loaded).
/// </summary>
public sealed class StrictStringEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public StrictStringEnumConverter()
        : base(namingPolicy: null, allowIntegerValues: false)
    {
    }
}

/// <summary>How a message is opened from the message list.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<MessageOpenMode>))]
public enum MessageOpenMode
{
    /// <summary>A double-click (or Enter) opens the message in its own window.</summary>
    DoubleClickOpensWindow = 0,

    /// <summary>A plain single click opens or updates a message window; Ctrl/Shift clicks only select.</summary>
    SingleClickOpensWindow = 1,

    /// <summary>Messages are read in the preview pane only.</summary>
    PreviewPaneOnly = 2,
}

/// <summary>Application-wide behaviour settings.</summary>
public sealed record GeneralSettings
{
    /// <summary>UI culture name ("en", "cs") or null to follow the operating system.</summary>
    public string? Language { get; init; }

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public bool CompactMode { get; init; } = true;

    public bool StartMinimized { get; init; }

    public bool MinimizeToTray { get; init; } = true;

    public bool CloseToTray { get; init; } = true;

    public bool StartWithOperatingSystem { get; init; }

    public bool NotificationsEnabled { get; init; } = true;

    /// <summary>Hide subject and sender in OS notifications (lock-screen privacy).</summary>
    public bool HideNotificationDetails { get; init; }

    /// <summary>Notify about messages found during an account's first synchronization (off by default).</summary>
    public bool NotifyOnInitialSync { get; init; }

    public string? DefaultSoundName { get; init; }

    /// <summary>Do-not-disturb window in local time; both null = disabled.</summary>
    public TimeOnly? DoNotDisturbFrom { get; init; }

    public TimeOnly? DoNotDisturbUntil { get; init; }

    /// <summary>Maximum number of accounts synchronized at the same time.</summary>
    public int MaxConcurrentSyncs { get; init; } = 4;

    /// <summary>Days of message metadata kept in the local cache after it disappears from view.</summary>
    public int CacheRetentionDays { get; init; } = 30;

    /// <summary>Upper bound of destructive rule actions per rule execution pass.</summary>
    public int MaxDestructiveRuleActionsPerRun { get; init; } = 25;

    /// <summary>How a message is opened from the list. Opening never changes the read state on the server.</summary>
    public MessageOpenMode MessageOpenMode { get; init; } = MessageOpenMode.DoubleClickOpensWindow;
}

/// <summary>Persisted window/layout preferences; purely cosmetic and safe to reset.</summary>
public sealed record UiPreferences
{
    public double? WindowWidth { get; init; }

    public double? WindowHeight { get; init; }

    public double? WindowX { get; init; }

    public double? WindowY { get; init; }

    public bool WindowMaximized { get; init; }

    public double? NavigationPaneWidth { get; init; }

    public double? PreviewPaneHeight { get; init; }

    public bool PreviewPaneVisible { get; init; } = true;

    public IReadOnlyList<ColumnLayout> Columns { get; init; } = [];

    public string? SortColumn { get; init; }

    public bool SortDescending { get; init; } = true;

    /// <summary>Last normal-state bounds of a message window (shared by all message windows); null = default.</summary>
    public WindowPlacement? MessageWindow { get; init; }
}

/// <summary>Position (physical pixels) and size (device-independent units) of a window in its normal state.</summary>
public sealed record WindowPlacement
{
    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }

    public bool Maximized { get; init; }
}

public sealed record ColumnLayout(string Id, int DisplayIndex, double Width, bool IsVisible);

/// <summary>
/// Root of the versioned JSON configuration file. Contains no secrets: credentials are referenced
/// through <see cref="Security.SecretReference"/> only (spec sections 11 and 13).
/// </summary>
public sealed record AppConfiguration
{
    /// <summary>Schema version written by this build. See docs/architecture/configuration.md.</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public GeneralSettings General { get; init; } = new();

    public UiPreferences Ui { get; init; } = new();

    public IReadOnlyList<AccountSettings> Accounts { get; init; } = [];

    public IReadOnlyList<MailRule> Rules { get; init; } = [];

    /// <summary>User-supplied OAuth registrations for advanced mode (public client data only).</summary>
    public IReadOnlyList<OAuthProviderRegistration> CustomOAuthRegistrations { get; init; } = [];
}
