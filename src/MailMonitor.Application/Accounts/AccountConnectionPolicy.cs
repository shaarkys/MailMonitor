using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Accounts;

/// <summary>
/// Rules for changing the connection of an existing account. <see cref="AccountService"/> enforces them on every update;
/// the UI uses the same rules to explain them and to refuse a connection test that would break them.
/// </summary>
public static class AccountConnectionPolicy
{
    /// <summary>
    /// The edited account would send its password to another host than the stored account does. The stored password belongs
    /// to the stored host, so the user must enter a password for the new one. Port, security and user name may change
    /// without it: the password still reaches only the host it was entered for.
    /// </summary>
    public static bool RequiresNewPassword(AccountSettings stored, AccountSettings edited)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(edited);
        return edited.Authentication.Kind is AuthenticationKind.Password or AuthenticationKind.AppPassword
            && !SameHost(stored.Server, edited.Server);
    }

    /// <summary>
    /// The edit moves an OAuth account to another server endpoint. The server of an OAuth account is bound to the provider
    /// that issues its tokens and cannot be edited.
    /// </summary>
    public static bool ChangesOAuthServer(AccountSettings stored, AccountSettings edited)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(edited);
        return edited.Authentication.Kind == AuthenticationKind.OAuth2 && !SameEndpoint(stored.Server, edited.Server);
    }

    /// <summary>
    /// Another host or login name may mean another mailbox: message identifiers, cursors and local message state of the
    /// stored account do not apply to it. Only IMAP and POP3 accounts have a server and login name.
    /// </summary>
    public static bool IsDifferentMailbox(AccountSettings stored, AccountSettings edited)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(edited);
        return edited.Protocol is MailProtocol.Imap or MailProtocol.Pop3
            && (!SameHost(stored.Server, edited.Server) || !string.Equals(LoginName(stored), LoginName(edited), StringComparison.Ordinal));
    }

    /// <summary>The server endpoint or login name differs, so running connections of the account are outdated.</summary>
    public static bool IsDifferentConnection(AccountSettings stored, AccountSettings edited) =>
        IsDifferentMailbox(stored, edited) || !SameEndpoint(stored.Server, edited.Server);

    /// <summary>The name an IMAP/POP3 account signs in with: the user name, or the e-mail address when none is set.</summary>
    public static string LoginName(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return (string.IsNullOrWhiteSpace(account.UserName) ? account.EmailAddress : account.UserName) ?? string.Empty;
    }

    private static bool SameHost(ServerEndpoint? left, ServerEndpoint? right) =>
        string.Equals(left?.Host, right?.Host, StringComparison.OrdinalIgnoreCase);

    private static bool SameEndpoint(ServerEndpoint? left, ServerEndpoint? right) =>
        SameHost(left, right) && left?.Port == right?.Port && left?.Security == right?.Security;
}
