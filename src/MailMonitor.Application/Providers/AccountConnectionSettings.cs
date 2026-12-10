using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Providers;

/// <summary>Distinguishes settings changes that require a new provider instance from cosmetic ones.</summary>
internal static class AccountConnectionSettings
{
    private static readonly AccountNotificationSettings NeutralNotifications = new();
    private static readonly IReadOnlyList<string> NeutralFolders = [];
    private static readonly IReadOnlyList<Guid> NeutralRuleIds = [];

    /// <summary>
    /// The settings with every property neutralized that a provider does not depend on (name, colour,
    /// order, schedule, notifications, monitored folders, rules, enabled flag). Two accounts whose
    /// parts are equal can share one provider instance.
    /// </summary>
    public static AccountSettings ConnectionRelevantPart(AccountSettings settings) => settings with
    {
        DisplayName = string.Empty,
        Color = null,
        SortOrder = 0,
        PollInterval = TimeSpan.Zero,
        Notifications = NeutralNotifications,
        MonitoredFolders = NeutralFolders,
        RuleIds = NeutralRuleIds,
        IsEnabled = true,
    };

    public static bool AreEquivalent(AccountSettings left, AccountSettings right) =>
        ConnectionRelevantPart(left) == ConnectionRelevantPart(right);
}
