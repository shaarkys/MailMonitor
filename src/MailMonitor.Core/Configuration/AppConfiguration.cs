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

/// <summary>
/// How the account colour marks messages in lists that mix accounts ("All accounts", flat account lists). A rule
/// highlight colour always takes precedence over the account colour (rule highlight &gt; account tint).
/// </summary>
[JsonConverter(typeof(StrictStringEnumConverter<MessageListAccountColorStyle>))]
public enum MessageListAccountColorStyle
{
    /// <summary>A coloured bar in the Account column (default).</summary>
    Stripe = 0,

    /// <summary>The whole row is tinted with a low-alpha account colour; the Account column bar stays.</summary>
    RowTint = 1,

    /// <summary>A coloured edge on the left of the whole row.</summary>
    LeftBorder = 2,

    /// <summary>No account colour in the message list.</summary>
    None = 3,
}

/// <summary>When viewing a message marks it as read in this application.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<MarkReadOnViewMode>))]
public enum MarkReadOnViewMode
{
    /// <summary>Viewing never marks a message as read.</summary>
    Never = 0,

    /// <summary>Opening a message in its own window marks it as read.</summary>
    MessageWindow = 1,

    /// <summary>Opening a message window, or keeping a message selected in the preview pane for a moment, marks it as read (default).</summary>
    PreviewAndWindow = 2,
}

/// <summary>Which count the tray icon shows as a number badge (PopMan-like).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<TrayCountMode>))]
public enum TrayCountMode
{
    /// <summary>No number on the tray icon.</summary>
    None = 0,

    /// <summary>The number of new messages (default).</summary>
    New = 1,

    /// <summary>The number of unread messages.</summary>
    Unread = 2,

    /// <summary>The number of new messages when there are any, otherwise the number of unread messages (different badge colours).</summary>
    NewAndUnread = 3,
}

/// <summary>How new mail is announced (Settings > Notifications).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<NotificationPopupMode>))]
public enum NotificationPopupMode
{
    /// <summary>No popup; only the tray icon and the message list show new mail.</summary>
    None = 0,

    /// <summary>A small popup window in the corner of the desktop, also while the main window is hidden (default).</summary>
    Desktop = 1,

    /// <summary>A toast inside the main window (visible only while that window is).</summary>
    InWindow = 2,
}

/// <summary>What the Delete command (Delete key, Trash button, context menu) does with the selected messages.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<DeleteMode>))]
public enum DeleteMode
{
    /// <summary>The messages are moved to the Trash right away (after the confirmation, if enabled). Default.</summary>
    Immediate = 0,

    /// <summary>
    /// The messages are only marked for deletion in this application (pressing Delete again unmarks them); "Delete marked"
    /// later moves every marked message to the Trash in one batch.
    /// </summary>
    MarkForDeletion = 1,
}

/// <summary>How the main window lets the user choose an account: a navigation tree on the left, or a row of tabs.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<NavigationLayout>))]
public enum NavigationLayout
{
    /// <summary>The account and folder tree on the left (default).</summary>
    SidePanel = 0,

    /// <summary>A horizontal strip of account tabs above the message list; folders are chosen in a combo box.</summary>
    Tabs = 1,
}

/// <summary>Application-wide behaviour settings.</summary>
public sealed record GeneralSettings
{
    /// <summary>UI culture name ("en", "cs") or null to follow the operating system.</summary>
    public string? Language { get; init; }

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public bool CompactMode { get; init; } = true;

    /// <summary>How the account colour marks rows of the message list (Settings > Appearance).</summary>
    public MessageListAccountColorStyle AccountColorStyle { get; init; } = MessageListAccountColorStyle.Stripe;

    public bool StartMinimized { get; init; }

    public bool MinimizeToTray { get; init; } = true;

    public bool CloseToTray { get; init; } = true;

    /// <summary>
    /// The user turned autostart on in Settings. The real state is always read from the operating system
    /// (<see cref="Platform.IAutoStartService"/>); this value only allows a broken entry to be repaired at startup.
    /// </summary>
    public bool StartWithOperatingSystem { get; init; }

    public bool NotificationsEnabled { get; init; } = true;

    /// <summary>How new mail is announced while <see cref="NotificationsEnabled"/> is on.</summary>
    public NotificationPopupMode NotificationPopup { get; init; } = NotificationPopupMode.Desktop;

    /// <summary>Seconds until the desktop popup hides itself; 0 = it stays until it is closed.</summary>
    public int NotificationPopupSeconds { get; init; } = 10;

    /// <summary>Hold the desktop popup back while a full-screen application or presentation is active.</summary>
    public bool NotificationPopupRespectsFullScreen { get; init; } = true;

    /// <summary>Hold the desktop popup back while the operating system's own "do not disturb" is on (where it can be read).</summary>
    public bool NotificationPopupRespectsSystemDoNotDisturb { get; init; } = true;

    /// <summary>Show one popup for the messages held back by the two settings above once the reason is over.</summary>
    public bool NotificationPopupSummaryAfterwards { get; init; } = true;

    /// <summary>Hide subject and sender in OS notifications (lock-screen privacy).</summary>
    public bool HideNotificationDetails { get; init; }

    /// <summary>Notify about messages found during an account's first synchronization (off by default).</summary>
    public bool NotifyOnInitialSync { get; init; }

    /// <summary>Sound for new mail (<see cref="NotificationSounds"/>); null = the standard sound, empty = silent.</summary>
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

    /// <summary>When viewing a message marks it as read in this application (local read state, Settings > Reading).</summary>
    public MarkReadOnViewMode MarkReadOnView { get; init; } = MarkReadOnViewMode.PreviewAndWindow;

    /// <summary>
    /// Viewing a message also marks it as read on the server, where the provider supports it and the account is in manage
    /// mode. Off by default: viewing then changes only the local read state.
    /// </summary>
    public bool MarkReadOnServerOnView { get; init; }

    /// <summary>
    /// Ask before a link of a message is opened. When false only links without a warning open at once; a link with a warning
    /// (for example a misleading address) always asks.
    /// </summary>
    public bool ConfirmOpenLinks { get; init; } = true;

    /// <summary>Show messages with their HTML formatting where possible (the switch in the preview). Off: plain text.</summary>
    public bool ShowFormattedMessages { get; init; }

    /// <summary>
    /// Formatted messages also load their pictures from the internet without asking, except in junk folders. Off: only after a
    /// click in the message. The sender can see such a download.
    /// </summary>
    public bool LoadRemotePictures { get; init; }

    /// <summary>"All accounts" shows a heading per account.</summary>
    public bool GroupAllAccountsByAccount { get; init; }

    /// <summary>"All accounts" shows a heading per folder, below the account headings when both are on.</summary>
    public bool GroupAllAccountsByFolder { get; init; }

    /// <summary>The count shown as a number on the tray icon.</summary>
    public TrayCountMode TrayCountMode { get; init; } = TrayCountMode.New;

    /// <summary>What the Delete command does (Settings > Deleting): move to the Trash now, or mark for a later batch.</summary>
    public DeleteMode DeleteMode { get; init; } = DeleteMode.Immediate;

    /// <summary>Ask before messages are moved to the Trash (single messages and the "Delete marked" batch).</summary>
    public bool ConfirmMoveToTrash { get; init; } = true;

    /// <summary>Ask before messages are deleted permanently (Shift+Delete, "Delete permanently").</summary>
    public bool ConfirmPermanentDelete { get; init; } = true;

    /// <summary>Account navigation of the main window (Settings > Appearance, View > Account tabs).</summary>
    public NavigationLayout NavigationLayout { get; init; } = NavigationLayout.SidePanel;
}

/// <summary>
/// Update preferences (Settings > Updates). A check only reads the project's public release list; nothing is downloaded or
/// installed by the application (ADR 0013).
/// </summary>
public sealed record UpdateSettings
{
    /// <summary>The only update source: the project's GitHub releases.</summary>
    public const string GitHubReleasesSource = "GitHubReleases";

    /// <summary>Check for a new version once a day. Off by default: without it the application contacts no update server on its own.</summary>
    public bool CheckAutomatically { get; init; }

    /// <summary>Offer pre-release versions too. An installed pre-release always gets newer pre-releases.</summary>
    public bool IncludePrereleases { get; init; }

    /// <summary>Where updates come from; always <see cref="GitHubReleasesSource"/> (shown read-only).</summary>
    public string Source { get; init; } = GitHubReleasesSource;

    /// <summary>When the last automatic check got an answer; null = never.</summary>
    public DateTimeOffset? LastAutomaticCheckUtc { get; init; }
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

    /// <summary>The bar with message commands above the preview.</summary>
    public bool MessageActionsVisible { get; init; } = true;

    public IReadOnlyList<ColumnLayout> Columns { get; init; } = [];

    public string? SortColumn { get; init; }

    public bool SortDescending { get; init; } = true;

    /// <summary>Last normal-state bounds of a message window (shared by all message windows); null = default.</summary>
    public WindowPlacement? MessageWindow { get; init; }

    /// <summary>The main window's global "Unread only" filter (overrides the accounts' read filters while on).</summary>
    public bool UnreadOnly { get; init; }

    /// <summary>The navigation node selected last in the main window; null = All accounts.</summary>
    public NavigationSelection? SelectedNavigation { get; init; }
}

/// <summary>
/// A navigation node of the main window: All accounts (no account), an account (no folder) or one of its folders (the
/// folder's synchronization scope ID). A node that no longer exists falls back to its account, else to All accounts.
/// </summary>
public sealed record NavigationSelection
{
    public AccountId? AccountId { get; init; }

    public string? FolderId { get; init; }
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

    /// <summary>How rules are executed (body retrieval for body conditions). Missing in older files: defaults apply.</summary>
    public RuleExecutionSettings RuleExecution { get; init; } = new();

    /// <summary>Update preferences (stored only, no update check yet). Missing in older files: defaults apply.</summary>
    public UpdateSettings Updates { get; init; } = new();

    /// <summary>User-supplied OAuth registrations for advanced mode (public client data only).</summary>
    public IReadOnlyList<OAuthProviderRegistration> CustomOAuthRegistrations { get; init; } = [];
}
