using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Providers;

/// <summary>Distinguishes settings changes that require a new provider instance from cosmetic ones.</summary>
internal static class AccountConnectionSettings
{
    private static readonly AccountNotificationSettings NeutralNotifications = new();
    private static readonly IReadOnlyList<string> NeutralFolders = [];
    private static readonly AllFoldersMonitoringOptions NeutralAllFolders = new();
    private static readonly AccountViewSettings NeutralView = new();
    private static readonly IReadOnlyList<Guid> NeutralRuleIds = [];

    /// <summary>
    /// The settings with every property neutralized that a provider does not depend on (name, colour,
    /// order, schedule, notifications, choice of folders, view, rules, enabled flag). Two accounts whose
    /// parts are equal can share one provider instance. Every list must be neutralized: records compare lists by
    /// reference, and each load of the settings creates new ones.
    /// </summary>
    public static AccountSettings ConnectionRelevantPart(AccountSettings settings) => settings with
    {
        DisplayName = string.Empty,
        Color = null,
        SortOrder = 0,
        PollInterval = TimeSpan.Zero,
        Notifications = NeutralNotifications,
        MonitoredFolders = NeutralFolders,
        MonitorAllFolders = false,
        AllFolders = NeutralAllFolders,
        ExcludedFolders = NeutralFolders,
        View = NeutralView,
        RuleIds = NeutralRuleIds,
        IsEnabled = true,
    };

    public static bool AreEquivalent(AccountSettings left, AccountSettings right) =>
        ConnectionRelevantPart(left) == ConnectionRelevantPart(right);
}
