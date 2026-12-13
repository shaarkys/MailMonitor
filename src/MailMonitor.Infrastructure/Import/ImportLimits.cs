namespace MailMonitor.Infrastructure.Import;

/// <summary>Hard limits for untrusted import input (threat model T-IMPORT-1).</summary>
internal static class ImportLimits
{
    public const long MaxIniBytes = 4L * 1024 * 1024;
    public const long MaxRulesBytes = 2L * 1024 * 1024;
    public const long MaxAddressListBytes = 2L * 1024 * 1024;
    public const long MaxProfilesIniBytes = 256L * 1024;
    public const long MaxPrefsBytes = 16L * 1024 * 1024;

    public const int MaxAccounts = 500;
    public const int MaxRules = 2000;
    public const int MaxRuleItemChars = 64 * 1024;
    public const int MaxRuleTokens = 20_000;
    public const int MaxListEntries = 10_000;
    public const int MaxDefinitionValues = 5_000;
    public const int MaxSettingsKeys = 20_000;
    public const int MaxRegistryDepth = 8;
    public const int MaxRegistryValuesPerKey = 2_000;
    public const int MaxRegistryStringChars = 64 * 1024;
    public const int MaxNotices = 2_000;
    public const int MaxPrefs = 200_000;
    public const int MaxThunderbirdProfiles = 100;

    /// <summary>Maximum length of a single imported text value (names, hosts, user names).</summary>
    public const int MaxFieldChars = 1024;

    /// <summary>Original rule text kept for traceability.</summary>
    public const int MaxOriginalTextChars = 8 * 1024;
}
