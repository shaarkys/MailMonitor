using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Import;

/// <summary>
/// Identity of an account for duplicate detection during import: protocol family, normalized host and login name
/// (docs/migration/popman.md §9). API protocols have no host and use the e-mail address as login. The key contains a
/// user name and is therefore never logged or persisted; the import ledger stores only its SHA-256.
/// </summary>
public static class ImportAccountIdentity
{
    /// <summary>Returns the identity key, or null when the account lacks the data to compute one.</summary>
    public static string? GetKey(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var family = account.Protocol switch
        {
            MailProtocol.Imap => "imap",
            MailProtocol.Pop3 => "pop3",
            MailProtocol.MicrosoftGraph => "graph",
            MailProtocol.GmailApi => "gmailapi",
            _ => null,
        };
        if (family is null)
        {
            return null;
        }

        var login = account.Protocol is MailProtocol.Imap or MailProtocol.Pop3
            ? FirstNonEmpty(account.UserName, account.EmailAddress)
            : FirstNonEmpty(account.EmailAddress, account.UserName);
        if (login is null)
        {
            return null;
        }

        var host = string.Empty;
        if (account.Protocol is MailProtocol.Imap or MailProtocol.Pop3)
        {
            if (account.Server is null || string.IsNullOrWhiteSpace(account.Server.Host))
            {
                return null;
            }

            host = NormalizeHost(account.Server.Host);
        }

        return family + "|" + host + "|" + login.Trim().ToLowerInvariant();
    }

    /// <summary>Lower-case e-mail address for the "same address, different protocol" hint; null when absent.</summary>
    public static string? GetAddressKey(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var address = FirstNonEmpty(account.EmailAddress, account.UserName?.Contains('@', StringComparison.Ordinal) == true ? account.UserName : null);
        return address?.Trim().ToLowerInvariant();
    }

    private static string NormalizeHost(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : null;
}
