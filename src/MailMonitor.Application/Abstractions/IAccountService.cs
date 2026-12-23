using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Abstractions;

/// <summary>Account lifecycle on top of the configuration store, secret store and cache.</summary>
public interface IAccountService
{
    /// <summary>Raised after any account was added, changed or removed (on a background thread).</summary>
    event EventHandler? AccountsChanged;

    Task<IReadOnlyList<AccountSettings>> GetAccountsAsync(CancellationToken cancellationToken);

    /// <summary>Validates and persists a new account. Assigns <see cref="AccountSettings.SortOrder"/> at the end.</summary>
    Task<AccountSettings> AddAsync(AccountSettings account, CancellationToken cancellationToken);

    /// <summary>
    /// Validates and saves an edited account; the stored password is kept. Rejected with
    /// <see cref="AccountValidationException"/>: another protocol, another server host on a password account
    /// (<see cref="AccountValidationError.PasswordRequiredForHostChange"/>, use <see cref="UpdateWithPasswordAsync"/>) and
    /// another server on an OAuth account. When the host or login name changes, the cached messages, cursors and local
    /// message state of the account are deleted, because they may belong to another mailbox; the next synchronization is an
    /// initial one.
    /// </summary>
    Task<AccountSettings> UpdateAsync(AccountSettings account, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="UpdateAsync"/>, and replaces the stored password in the same step: when the password cannot be
    /// stored or the settings cannot be saved, neither changes. Required when the server host changes, so that a stored
    /// password is never sent to a host it was not entered for.
    /// </summary>
    Task<AccountSettings> UpdateWithPasswordAsync(AccountSettings account, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken);

    /// <summary>Removes the account, its stored credentials (secret store / token cache) and cached data.</summary>
    Task RemoveAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>Copies settings under a new ID and name. Credentials are never copied (spec section 8.1).</summary>
    Task<AccountSettings> DuplicateAsync(AccountId accountId, CancellationToken cancellationToken);

    Task SetEnabledAsync(AccountId accountId, bool enabled, CancellationToken cancellationToken);

    /// <summary>Stores a password/app password for the account in the secret store and links the reference.</summary>
    Task<AccountSettings> SetPasswordAsync(AccountId accountId, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken);
}

/// <summary>
/// Machine-readable account validation problems. The UI maps each code to a localized message;
/// <see cref="AccountValidationException.Errors"/> carries invariant English text for logs and tests.
/// </summary>
public enum AccountValidationError
{
    /// <summary>A problem without a specific code (only from the message-based constructors).</summary>
    Other = 0,
    DisplayNameRequired,
    ProtocolUnsupported,
    AccessModeUnsupported,
    ServerRequired,
    HostRequired,
    HostContainsWhitespace,
    HostHasSchemeOrPath,
    PortOutOfRange,
    TransportSecurityUnsupported,
    AuthenticationSettingsRequired,
    AuthenticationRequired,
    PasswordNotSupportedForProtocol,
    OAuthNotSupportedForMock,
    OAuthSettingsRequired,
    AuthenticationMethodUnsupported,
    OAuthRequiredForProtocol,
    PollIntervalTooShort,
    EmailAddressInvalid,
    MonitoredFolderEmpty,
    ColorInvalid,
    DuplicateAccountId,
    PasswordEmpty,
    PasswordNotApplicable,

    /// <summary>The server host of a password account changed without a new password.</summary>
    PasswordRequiredForHostChange,

    /// <summary>The server of an OAuth account is bound to its sign-in provider.</summary>
    OAuthServerChangeNotAllowed,
    ProtocolChangeNotSupported,
}

/// <summary>Validation problem of an account definition (no secrets).</summary>
public sealed class AccountValidationException : Exception
{
    public AccountValidationException(IReadOnlyList<AccountValidationError> codes, IReadOnlyList<string> errors)
        : base("Account settings are invalid: " + string.Join("; ", errors))
    {
        ArgumentNullException.ThrowIfNull(codes);
        Codes = codes;
        Errors = errors;
    }

    public AccountValidationException(IReadOnlyList<string> errors)
        : this(UncodedFor(errors), errors)
    {
    }

    public AccountValidationException() : this([]) { }

    public AccountValidationException(string message) : base(message)
    {
        Codes = [AccountValidationError.Other];
        Errors = [message];
    }

    public AccountValidationException(string message, Exception innerException) : base(message, innerException)
    {
        Codes = [AccountValidationError.Other];
        Errors = [message];
    }

    /// <summary>One code per entry of <see cref="Errors"/>, for localized presentation.</summary>
    public IReadOnlyList<AccountValidationError> Codes { get; }

    /// <summary>Invariant English descriptions (logs, diagnostics, tests); not for display.</summary>
    public IReadOnlyList<string> Errors { get; }

    private static AccountValidationError[] UncodedFor(IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return [.. errors.Select(_ => AccountValidationError.Other)];
    }
}
