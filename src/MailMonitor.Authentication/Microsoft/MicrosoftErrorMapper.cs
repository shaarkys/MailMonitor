using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using MailMonitor.Core.Authentication;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace MailMonitor.Authentication.Microsoft;

/// <summary>
/// Maps MSAL and transport exceptions to <see cref="TokenAcquisitionException"/> (microsoft.md §8). Branches on the
/// exception type, the MSAL error code, <see cref="UiRequiredExceptionClassification"/> and the AADSTS number; never
/// on description text. The resulting message contains only the AADSTS number and the correlation ID (both safe to
/// show and log), never the MSAL message, which can contain the user's sign-in name. The MSAL exception is therefore
/// not attached as inner exception.
/// </summary>
internal static partial class MicrosoftErrorMapper
{
    // Microsoft says the codes may change; unknown codes fall back to the generic per-type handling below.
    // OAuth error code sent by the identity platform when consent is missing (MSAL has no constant for it).
    private const string ConsentRequiredErrorCode = "consent_required";

    private static readonly HashSet<int> ConsentCodes = [65001, 65004, 90094, 90095];
    private static readonly HashSet<int> PolicyCodes = [53000, 53001, 53002, 53003, 53004, 50105, 50057];
    private static readonly HashSet<int> RevokedCodes = [50173];
    private static readonly HashSet<int> InteractionCodes = [50076, 50079, 50158, 50055, 50074, 50078, 70008, 700082, 70043];
    private static readonly HashSet<int> RegistrationCodes = [700016, 50011, 7000218, 70002, 50194, 500208, 9002331, 70011, 50020, 16000, 500011];

    /// <summary>Maps <paramref name="exception"/>; returns the input unchanged when it already is a token exception.</summary>
    public static TokenAcquisitionException Map(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is TokenAcquisitionException token)
        {
            return token;
        }

        var code = ExtractAadstsCode(exception);
        var correlation = (exception as MsalException)?.CorrelationId;
        var kind = Classify(exception, code);
        return new TokenAcquisitionException(kind, Describe(kind, code, correlation));
    }

    internal static TokenFailureKind Classify(Exception exception, int? code)
    {
        switch (exception)
        {
            case MsalUiRequiredException ui:
                if (IsIn(ConsentCodes, code) || ui.Classification == UiRequiredExceptionClassification.ConsentRequired
                    || ui.ErrorCode == ConsentRequiredErrorCode)
                {
                    return TokenFailureKind.ConsentRequired;
                }

                if (IsIn(PolicyCodes, code))
                {
                    return TokenFailureKind.PolicyBlocked;
                }

                if (IsIn(RevokedCodes, code) || (code is null && ui.ErrorCode == MsalError.InvalidGrantError))
                {
                    return TokenFailureKind.Revoked;
                }

                return TokenFailureKind.InteractionRequired;

            case MsalServiceException service:
                // The AADSTS number is more specific than the OAuth error code: Conditional Access blocks also arrive as
                // "access_denied", so the generic codes are only consulted after the number.
                if (IsIn(ConsentCodes, code))
                {
                    return TokenFailureKind.ConsentRequired;
                }

                if (IsIn(PolicyCodes, code))
                {
                    return TokenFailureKind.PolicyBlocked;
                }

                if (IsIn(RevokedCodes, code))
                {
                    return TokenFailureKind.Revoked;
                }

                if (IsIn(InteractionCodes, code))
                {
                    return TokenFailureKind.InteractionRequired;
                }

                if (IsIn(RegistrationCodes, code))
                {
                    return TokenFailureKind.NotConfigured;
                }

                if (service.ErrorCode is ConsentRequiredErrorCode or MsalError.AccessDenied)
                {
                    return TokenFailureKind.ConsentRequired;
                }

                if (service.StatusCode == 429 || service.StatusCode >= 500
                    || service.ErrorCode is MsalError.ServiceNotAvailable or MsalError.RequestTimeout or MsalError.RequestThrottled
                        or "temporarily_unavailable")
                {
                    return TokenFailureKind.Network;
                }

                return service.ErrorCode == MsalError.InvalidGrantError ? TokenFailureKind.Revoked : TokenFailureKind.Unknown;

            case MsalClientException client:
                return client.ErrorCode switch
                {
                    MsalError.AuthenticationCanceledError => TokenFailureKind.Cancelled,
                    MsalError.RequestTimeout => TokenFailureKind.Network,
                    MsalError.AccessDenied => TokenFailureKind.ConsentRequired,
                    MsalError.UserNullError or MsalError.NoAccountForLoginHint => TokenFailureKind.InteractionRequired,
                    _ => TokenFailureKind.Unknown,
                };

            case MsalCachePersistenceException:
                return TokenFailureKind.Unknown;

            // An OperationCanceledException that reaches the mapper did not come from the caller's token (callers rethrow
            // those first): it is an HTTP timeout inside MSAL.
            case HttpRequestException or SocketException or TimeoutException or OperationCanceledException:
                return TokenFailureKind.Network;

            default:
                return TokenFailureKind.Unknown;
        }
    }

    /// <summary>The AADSTS number from MSAL's error codes or message, or null.</summary>
    internal static int? ExtractAadstsCode(Exception exception)
    {
        if (exception is MsalServiceException { ErrorCodesForLogging: { Count: > 0 } codes })
        {
            foreach (var value in codes)
            {
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }

        var match = AadstsPattern().Match(exception.Message ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static bool IsIn(HashSet<int> set, int? code) => code is { } value && set.Contains(value);

    private static string Describe(TokenFailureKind kind, int? code, string? correlationId)
    {
        var text = kind switch
        {
            TokenFailureKind.InteractionRequired => "Microsoft requires you to sign in again.",
            TokenFailureKind.ConsentRequired => "Permission to access the mailbox has not been granted. Sign in again and accept the permission request; in an organization an administrator may have to approve the application.",
            TokenFailureKind.PolicyBlocked => "Your organization's sign-in policy blocks this application or this device. Contact your administrator.",
            TokenFailureKind.Revoked => "The sign-in was revoked (for example after a password change). Sign in again.",
            TokenFailureKind.NotConfigured => "The Microsoft application registration does not match this account or is incomplete (check the client ID, tenant, redirect URIs and supported account types).",
            TokenFailureKind.Network => "The Microsoft sign-in service could not be reached or is temporarily unavailable.",
            TokenFailureKind.Cancelled => "The sign-in was cancelled.",
            _ => "Microsoft sign-in failed.",
        };

        if (code is { } number)
        {
            text += string.Create(CultureInfo.InvariantCulture, $" (AADSTS{number})");
        }

        if (!string.IsNullOrWhiteSpace(correlationId) && Guid.TryParse(correlationId, out var correlation))
        {
            text += string.Create(CultureInfo.InvariantCulture, $" Correlation ID: {correlation:D}.");
        }

        return text;
    }

    [GeneratedRegex(@"\bAADSTS(\d{4,8})\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex AadstsPattern();
}
