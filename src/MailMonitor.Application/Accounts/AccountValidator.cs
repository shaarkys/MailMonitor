using System.Buffers;
using System.Globalization;
using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;

namespace MailMonitor.Application.Accounts;

/// <summary>
/// Structural validation of account definitions. Problems are reported as machine-readable
/// <see cref="AccountValidationError"/> codes (the UI localizes them) with invariant English
/// descriptions for logs and tests; neither contains credential material. Used by
/// <see cref="AccountService"/> and available to the UI for inline checks.
/// </summary>
public static class AccountValidator
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>Returns the English description of every validation problem; empty when valid.</summary>
    public static IReadOnlyList<string> Validate(AccountSettings account) => [.. ValidateCodes(account).Select(Describe)];

    /// <summary>Returns every validation problem of <paramref name="account"/> as a code; empty when valid.</summary>
    public static IReadOnlyList<AccountValidationError> ValidateCodes(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var errors = new List<AccountValidationError>();

        if (string.IsNullOrWhiteSpace(account.DisplayName))
        {
            errors.Add(AccountValidationError.DisplayNameRequired);
        }

        if (!Enum.IsDefined(account.Protocol))
        {
            errors.Add(AccountValidationError.ProtocolUnsupported);
            return errors;
        }

        if (!Enum.IsDefined(account.AccessMode))
        {
            errors.Add(AccountValidationError.AccessModeUnsupported);
        }

        ValidateServer(account, errors);
        ValidateAuthentication(account, errors);

        if (account.PollInterval < AccountSettings.MinimumPollInterval)
        {
            errors.Add(AccountValidationError.PollIntervalTooShort);
        }

        if (!string.IsNullOrEmpty(account.EmailAddress) && !IsPlausibleEmailAddress(account.EmailAddress))
        {
            errors.Add(AccountValidationError.EmailAddressInvalid);
        }

        if (account.MonitoredFolders.Any(string.IsNullOrWhiteSpace) || (account.ExcludedFolders ?? []).Any(string.IsNullOrWhiteSpace))
        {
            errors.Add(AccountValidationError.MonitoredFolderEmpty);
        }

        if (account.Color is not null && !IsHexColor(account.Color))
        {
            errors.Add(AccountValidationError.ColorInvalid);
        }

        return errors;
    }

    /// <summary>Throws <see cref="AccountValidationException"/> when the account is invalid.</summary>
    public static void EnsureValid(AccountSettings account)
    {
        var codes = ValidateCodes(account);
        if (codes.Count > 0)
        {
            throw CreateException(codes);
        }
    }

    /// <summary>Creates the exception for <paramref name="codes"/> with matching English descriptions.</summary>
    public static AccountValidationException CreateException(params IReadOnlyList<AccountValidationError> codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        return new AccountValidationException(codes, [.. codes.Select(Describe)]);
    }

    /// <summary>Invariant English description of a validation problem (logs and tests; the UI localizes the code).</summary>
    public static string Describe(AccountValidationError error) => error switch
    {
        AccountValidationError.DisplayNameRequired => "Display name must not be empty.",
        AccountValidationError.ProtocolUnsupported => "Protocol is not supported.",
        AccountValidationError.AccessModeUnsupported => "Access mode is not supported.",
        AccountValidationError.ServerRequired => "Server settings are required for IMAP and POP3 accounts.",
        AccountValidationError.HostRequired => "Server host name must not be empty.",
        AccountValidationError.HostContainsWhitespace => "Server host name must not contain whitespace.",
        AccountValidationError.HostHasSchemeOrPath => "Server host name must be a plain host name without a scheme or path.",
        AccountValidationError.PortOutOfRange => string.Create(
            CultureInfo.InvariantCulture,
            $"Server port must be between {ServerEndpoint.MinPort} and {ServerEndpoint.MaxPort}."),
        AccountValidationError.TransportSecurityUnsupported => "Transport security setting is not supported.",
        AccountValidationError.AuthenticationSettingsRequired => "Authentication settings are required.",
        AccountValidationError.AuthenticationRequired => "This account type requires authentication.",
        AccountValidationError.PasswordNotSupportedForProtocol => "Password authentication is only available for IMAP and POP3 accounts.",
        AccountValidationError.OAuthNotSupportedForMock => "The mock provider does not use OAuth.",
        AccountValidationError.OAuthSettingsRequired => "OAuth settings with a registration are required for OAuth authentication.",
        AccountValidationError.AuthenticationMethodUnsupported => "Authentication method is not supported.",
        AccountValidationError.OAuthRequiredForProtocol => "Microsoft Graph and Gmail API accounts require OAuth authentication.",
        AccountValidationError.PollIntervalTooShort => string.Create(
            CultureInfo.InvariantCulture,
            $"Poll interval must be at least {AccountSettings.MinimumPollInterval.TotalMinutes:0} minute(s)."),
        AccountValidationError.EmailAddressInvalid => "E-mail address must contain exactly one '@' with a non-empty name and domain.",
        AccountValidationError.MonitoredFolderEmpty => "Monitored folder identifiers must not be empty.",
        AccountValidationError.ColorInvalid => "Colour must have the form #RRGGBB.",
        AccountValidationError.DuplicateAccountId => "An account with the same identifier already exists.",
        AccountValidationError.PasswordEmpty => "The password must not be empty.",
        AccountValidationError.PasswordNotApplicable => "This account does not use password authentication.",
        AccountValidationError.PasswordRequiredForHostChange => "A new password is required because the server host changed.",
        AccountValidationError.OAuthServerChangeNotAllowed => "The server of an OAuth account cannot be changed.",
        AccountValidationError.ProtocolChangeNotSupported => "The protocol of an existing account cannot be changed.",
        _ => "The account settings are invalid.",
    };

    /// <summary>Exactly one '@', non-empty local part and domain, no whitespace or control characters.</summary>
    public static bool IsPlausibleEmailAddress(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var at = value.IndexOf('@', StringComparison.Ordinal);
        return at > 0
            && at < value.Length - 1
            && value.IndexOf('@', at + 1) < 0
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }

    private static bool HasSchemeOrPath(string host) =>
        host.Contains("://", StringComparison.Ordinal) || host.Contains('/', StringComparison.Ordinal);

    private static void ValidateServer(AccountSettings account, List<AccountValidationError> errors)
    {
        if (account.Protocol is not (MailProtocol.Imap or MailProtocol.Pop3))
        {
            return;
        }

        if (account.Server is null)
        {
            errors.Add(AccountValidationError.ServerRequired);
            return;
        }

        var host = account.Server.Host;
        if (string.IsNullOrWhiteSpace(host))
        {
            errors.Add(AccountValidationError.HostRequired);
        }
        else if (host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errors.Add(AccountValidationError.HostContainsWhitespace);
        }
        else if (HasSchemeOrPath(host))
        {
            errors.Add(AccountValidationError.HostHasSchemeOrPath);
        }

        if (account.Server.Port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort)
        {
            errors.Add(AccountValidationError.PortOutOfRange);
        }

        if (!Enum.IsDefined(account.Server.Security))
        {
            errors.Add(AccountValidationError.TransportSecurityUnsupported);
        }
    }

    private static void ValidateAuthentication(AccountSettings account, List<AccountValidationError> errors)
    {
        var authentication = account.Authentication;
        if (authentication is null)
        {
            errors.Add(AccountValidationError.AuthenticationSettingsRequired);
            return;
        }

        switch (authentication.Kind)
        {
            case AuthenticationKind.None:
                if (account.Protocol != MailProtocol.Mock)
                {
                    errors.Add(AccountValidationError.AuthenticationRequired);
                }

                break;

            case AuthenticationKind.Password:
            case AuthenticationKind.AppPassword:
                if (account.Protocol is not (MailProtocol.Imap or MailProtocol.Pop3))
                {
                    errors.Add(AccountValidationError.PasswordNotSupportedForProtocol);
                }

                break;

            case AuthenticationKind.OAuth2:
                if (account.Protocol == MailProtocol.Mock)
                {
                    errors.Add(AccountValidationError.OAuthNotSupportedForMock);
                }
                else if (authentication.OAuth is null || string.IsNullOrWhiteSpace(authentication.OAuth.RegistrationId))
                {
                    errors.Add(AccountValidationError.OAuthSettingsRequired);
                }

                break;

            default:
                errors.Add(AccountValidationError.AuthenticationMethodUnsupported);
                break;
        }

        if (account.Protocol is MailProtocol.MicrosoftGraph or MailProtocol.GmailApi
            && authentication.Kind != AuthenticationKind.OAuth2)
        {
            errors.Add(AccountValidationError.OAuthRequiredForProtocol);
        }
    }

    private static bool IsHexColor(string value) =>
        value.Length == 7 && value[0] == '#' && !value.AsSpan(1).ContainsAnyExcept(HexDigits);
}
