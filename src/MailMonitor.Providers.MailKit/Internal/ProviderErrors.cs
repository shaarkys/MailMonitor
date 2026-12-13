using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Security;
using MimeKit;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Security.Redaction;
using MailMonitor.Security.Text;
using MailMonitor.Security.Tokens;

namespace MailMonitor.Providers.MailKit.Internal;

/// <summary>
/// Maps MailKit, socket and credential exceptions to <see cref="MailProviderException"/> categories
/// (imap-pop3.md §8, provider-contract.md §6). Messages never contain credentials; server text is
/// included only after control/bidi removal, e-mail address masking and truncation.
/// </summary>
internal static class ProviderErrors
{
    private const int MaxServerTextLength = 200;

    // Server responses that reliably mean "the account or protocol is blocked by policy", not a wrong
    // password: RFC 5530 [CONTACTADMIN], Gmail [WEBALERT], Exchange Online "BasicAuthBlocked" and explicit
    // "IMAP/POP is disabled" wording.
    private static readonly string[] PolicyMarkers =
    [
        "[CONTACTADMIN]", "[WEBALERT", "BasicAuthBlocked", "IMAP is disabled", "IMAP access is disabled",
        "IMAP4 is disabled", "POP is disabled", "POP3 is disabled", "POP access is disabled", "POP3 access is disabled",
        "[PRIVACYREQUIRED]",
    ];

    private static readonly string[] ThrottleMarkers = ["[UNAVAILABLE]", "[IN-USE]", "[LOGIN-DELAY]", "[SYS/TEMP]", "[INUSE]"];

    /// <summary>Server text made safe for logs and UI.</summary>
    public static string SafeServerText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return SensitiveDataRedactor.Redact(DisplayTextSanitizer.CleanSingleLine(text, MaxServerTextLength));
    }

    /// <summary>True when the exception means the connection is gone or unusable.</summary>
    public static bool IsConnectionLoss(Exception exception) => exception is
        IOException or SocketException or ServiceNotConnectedException or ImapProtocolException or Pop3ProtocolException
        or ProtocolException or ObjectDisposedException or TimeoutException;

    /// <summary>Maps an exception from a protocol call. <see cref="OperationCanceledException"/> must be handled by the caller.</summary>
    public static MailProviderException Map(Exception exception, string? tlsFailureDetail = null)
    {
        return exception switch
        {
            MailProviderException provider => provider,
            SslHandshakeException ssl => new MailProviderException(
                ProviderErrorCategory.TlsFailure,
                tlsFailureDetail ?? "The TLS handshake with the server failed.",
                ssl),
            System.Security.Authentication.AuthenticationException tls => new MailProviderException(
                ProviderErrorCategory.TlsFailure,
                tlsFailureDetail ?? "The TLS handshake with the server failed.",
                tls),
            global::MailKit.Security.AuthenticationException auth => MapAuthentication(auth),
            SecretStoreException secret => new MailProviderException(
                ProviderErrorCategory.CredentialStoreUnavailable, "The credential store is unavailable.", secret),
            TokenAudienceViolationException audience => new MailProviderException(
                ProviderErrorCategory.Configuration, "The access token is not valid for this server.", audience),
            TokenAcquisitionException token => MapToken(token),
            FolderNotFoundException folder => new MailProviderException(
                ProviderErrorCategory.NotFound, "The folder does not exist on the server.", folder),
            MessageNotFoundException message => new MailProviderException(
                ProviderErrorCategory.NotFound, "The message does not exist on the server.", message),
            ImapCommandException imap => MapCommand(imap, imap.ResponseText, imap.ErrorType, imap.IsTransient),
            Pop3CommandException pop => MapPop3Command(pop),
            ProtocolException protocol when protocol.ErrorType is ProtocolErrorType.UnexpectedDisconnect or ProtocolErrorType.ServerDisconnected =>
                new MailProviderException(ProviderErrorCategory.Network, "The server closed the connection.", protocol),
            ProtocolException protocol when protocol.ErrorType == ProtocolErrorType.ResponseTooLarge =>
                new MailProviderException(ProviderErrorCategory.LimitExceeded, "The server response exceeded a size limit.", protocol),
            ProtocolException protocol => new MailProviderException(
                ProviderErrorCategory.Protocol, "The server sent an unexpected response.", protocol),
            ServiceNotConnectedException notConnected => new MailProviderException(
                ProviderErrorCategory.Network, "The connection to the server was lost.", notConnected),
            SocketException socket => new MailProviderException(
                ProviderErrorCategory.Network, $"The server could not be reached ({socket.SocketErrorCode}).", socket),
            TimeoutException timeout => new MailProviderException(
                ProviderErrorCategory.Network, "The server did not respond in time.", timeout),
            IOException io => new MailProviderException(
                ProviderErrorCategory.Network, io.InnerException is SocketException inner
                    ? $"The connection to the server failed ({inner.SocketErrorCode})."
                    : "The connection to the server failed.", io),
            NotSupportedException notSupported => new MailProviderException(
                ProviderErrorCategory.NotSupported, "The server does not support this operation.", notSupported),
            FormatException format => new MailProviderException(
                ProviderErrorCategory.Protocol, "The server sent malformed data.", format),

            // Arbitrary exception messages may contain server text; only the type name is reported.
            _ => new MailProviderException(ProviderErrorCategory.Unknown, $"Unexpected error ({exception.GetType().Name}).", exception),
        };
    }

    public static MailProviderException MapAuthentication(global::MailKit.Security.AuthenticationException exception, IReadOnlyCollection<string>? serverAlerts = null)
    {
        var text = serverAlerts is { Count: > 0 } ? exception.Message + " " + string.Join(' ', serverAlerts) : exception.Message;
        if (ContainsAny(text, PolicyMarkers))
        {
            return new MailProviderException(
                ProviderErrorCategory.PolicyBlocked,
                "The server refused the sign-in because of an account or organization policy: " + SafeServerText(text),
                exception);
        }

        if (ContainsAny(text, ThrottleMarkers))
        {
            return new MailProviderException(
                ProviderErrorCategory.Throttled,
                "The server is temporarily refusing sign-in: " + SafeServerText(text),
                exception);
        }

        return new MailProviderException(
            ProviderErrorCategory.AuthenticationFailed,
            "The server rejected the credentials.",
            exception);
    }

    private static MailProviderException MapToken(TokenAcquisitionException exception) => exception.Kind switch
    {
        TokenFailureKind.InteractionRequired or TokenFailureKind.ConsentRequired or TokenFailureKind.Revoked =>
            new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "Sign-in is required.", exception),
        TokenFailureKind.PolicyBlocked =>
            new MailProviderException(ProviderErrorCategory.PolicyBlocked, "Sign-in is blocked by policy.", exception),
        TokenFailureKind.NotConfigured =>
            new MailProviderException(ProviderErrorCategory.Configuration, "OAuth is not configured for this account.", exception),
        TokenFailureKind.Network =>
            new MailProviderException(ProviderErrorCategory.Network, "The sign-in service could not be reached.", exception),
        _ => new MailProviderException(ProviderErrorCategory.Unknown, "Token acquisition failed.", exception),
    };

    private static MailProviderException MapCommand(Exception exception, string? responseText, CommandErrorType errorType, bool isTransient)
    {
        var safe = SafeServerText(responseText);
        var suffix = safe.Length > 0 ? ": " + safe : ".";
        if (ContainsAny(responseText, PolicyMarkers))
        {
            return new MailProviderException(ProviderErrorCategory.PolicyBlocked, "The server refused the request because of a policy" + suffix, exception);
        }

        var category = errorType switch
        {
            CommandErrorType.NotFound => ProviderErrorCategory.NotFound,
            CommandErrorType.NotSupported or CommandErrorType.InvalidCommand => ProviderErrorCategory.NotSupported,
            CommandErrorType.LimitExceeded or CommandErrorType.InUse or CommandErrorType.TemporaryFailure => ProviderErrorCategory.Throttled,
            CommandErrorType.QuotaExceeded => ProviderErrorCategory.LimitExceeded,
            _ when isTransient => ProviderErrorCategory.Throttled,
            _ => ProviderErrorCategory.Protocol,
        };

        return new MailProviderException(category, "The server rejected the command" + suffix, exception);
    }

    private static MailProviderException MapPop3Command(Pop3CommandException exception)
    {
        if (string.Equals(exception.ResponseCode, "AUTH", StringComparison.OrdinalIgnoreCase))
        {
            return new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "The server rejected the credentials.", exception);
        }

        return MapCommand(exception, exception.StatusText, exception.ErrorType, exception.IsTransient);
    }

    private static bool ContainsAny(string? text, string[] markers) =>
        !string.IsNullOrEmpty(text) && markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
}
