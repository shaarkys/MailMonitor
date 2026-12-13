using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.AccountSetup;

/// <summary>Rules derived from the verified provider presets.</summary>
public static class ProviderPresetCatalogExtensions
{
    /// <summary>
    /// DNS suffixes of Microsoft-hosted mailboxes (Exchange Online / Microsoft 365 and Outlook.com). A host that equals
    /// one of them or is a sub-domain of one is OAuth-only, whatever the catalog contains. Sources:
    /// <list type="bullet">
    /// <item><c>office365.com</c>: the code-defined host suffix of the <c>outlook-com</c> and <c>microsoft-365</c> presets
    /// (<c>ProviderPresetCatalog</c>, docs/providers/presets.md §2) and Thunderbird's Microsoft host map
    /// (docs/authentication/microsoft.md §9.2).</item>
    /// <item><c>outlook.com</c>, <c>hotmail.com</c>: Microsoft consumer hosts (<c>imap-mail.outlook.com</c>,
    /// <c>pop-mail.outlook.com</c>, <c>*.outlook.com</c>, <c>*.hotmail.com</c>, docs/migration/popman.md §4.1; Thunderbird's
    /// Microsoft host map, microsoft.md §9.2).</item>
    /// </list>
    /// Basic authentication is disabled for all of them (microsoft.md §10, overview.md §2.1).
    /// </summary>
    private static readonly string[] MicrosoftHostedSuffixes = ["office365.com", "outlook.com", "hotmail.com"];

    /// <summary>
    /// Exact Microsoft host names outside <see cref="MicrosoftHostedSuffixes"/>: <c>outlook.office.com</c> is the Exchange
    /// Online resource host (microsoft.md §5.1). Only the exact name: the docs name no other <c>office.com</c> mail host.
    /// </summary>
    private static readonly string[] MicrosoftHostedExactHosts = ["outlook.office.com"];

    /// <summary>
    /// True when a password must never be sent to <paramref name="host"/> because the mailbox there accepts only OAuth 2.0
    /// (docs/authentication/overview.md §1 criterion 4, §2.1), whatever an autoconfig file, ISPDB or the user enters:
    /// <list type="bullet">
    /// <item>any Microsoft-hosted mailbox host (<c>*.office365.com</c>, <c>*.outlook.com</c>, <c>*.hotmail.com</c>,
    /// <c>outlook.office.com</c>), matched by DNS suffix on label boundaries, so other names Microsoft serves
    /// mailboxes under are covered, not only the preset host <c>outlook.office365.com</c>;</item>
    /// <item>any host of a verified preset whose incoming servers on that host all accept only OAuth 2.0.</item>
    /// </list>
    /// The host is compared case-insensitively after trimming and removing one trailing dot. Look-alike names
    /// (<c>office365.com.evil.example</c>, <c>notoutlook.com</c>) do not match.
    /// </summary>
    public static bool IsOAuthOnlyHost(this IProviderPresetCatalog catalog, string? host)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalized = Normalize(host);
        if (normalized.Length == 0)
        {
            return false;
        }

        if (IsMicrosoftHostedMailboxHost(normalized))
        {
            return true;
        }

        var servers = catalog.Presets
            .Where(p => p.IsVerified)
            .SelectMany(p => p.IncomingServers)
            .Where(s => string.Equals(Normalize(s.Endpoint.Host), normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return servers.Count > 0 && servers.All(s => s.Authentication.Count > 0 && s.Authentication.All(a => a == AuthenticationKind.OAuth2));
    }

    /// <summary>True for Microsoft-hosted mailbox hosts (see <see cref="IsOAuthOnlyHost"/>); expects a normalized host.</summary>
    private static bool IsMicrosoftHostedMailboxHost(string normalizedHost) =>
        MicrosoftHostedExactHosts.Contains(normalizedHost, StringComparer.OrdinalIgnoreCase)
        || MicrosoftHostedSuffixes.Any(suffix => EmailAddressNormalizer.IsSameOrSubdomain(normalizedHost, suffix));

    private static string Normalize(string host)
    {
        var trimmed = host.Trim();
        return trimmed.EndsWith('.') ? trimmed[..^1] : trimmed;
    }
}
