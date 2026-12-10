using System.Globalization;
using System.Net;
using MailMonitor.Core.Authentication;
using MailMonitor.Security.Text;

namespace MailMonitor.Security.Tokens;

/// <summary>
/// Raised when code attempts to send a token for a resource to a host that is not one of the
/// resource's <see cref="OAuthResource.AllowedHosts"/> (oauth-security-checklist T1). Contains the
/// resource ID and the (escaped) host name only; never token material.
/// </summary>
public sealed class TokenAudienceViolationException : Exception
{
    public TokenAudienceViolationException()
        : base("A token was about to be sent to a host outside its audience.")
    {
    }

    public TokenAudienceViolationException(string message)
        : base(message)
    {
    }

    public TokenAudienceViolationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public TokenAudienceViolationException(string resourceId, string host)
        : base(string.Create(
            CultureInfo.InvariantCulture,
            $"Refusing to send a token for resource '{DisplayTextSanitizer.EscapeInvisible(resourceId, 100)}' to host '{DisplayTextSanitizer.EscapeInvisible(host, 255)}': the host is not in the resource's allowed host list."))
    {
        ResourceId = resourceId;
        Host = host;
    }

    /// <summary>Resource whose token was about to be sent.</summary>
    public string? ResourceId { get; }

    /// <summary>The rejected host as supplied by the caller.</summary>
    public string? Host { get; }
}

/// <summary>
/// Client-side token-to-host binding. A host is allowed only when it equals one of the resource's
/// allowed hosts exactly (case-insensitive) after IDN normalization to ASCII and removal of a
/// single trailing dot. There is no wildcard or suffix matching. IP literals are allowed only
/// when the same address is listed explicitly.
/// </summary>
public static class TokenAudienceGuard
{
    private const int MaxHostLength = 253;

    /// <summary>Returns whether a token for <paramref name="resource"/> may be sent to <paramref name="host"/>.</summary>
    public static bool IsHostAllowed(OAuthResource resource, string host)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (!TryNormalize(host, out var normalized) || resource.AllowedHosts is null)
        {
            return false;
        }

        foreach (var allowed in resource.AllowedHosts)
        {
            if (TryNormalize(allowed, out var allowedNormalized)
                && string.Equals(normalized, allowedNormalized, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Throws <see cref="TokenAudienceViolationException"/> unless the host is allowed.</summary>
    public static void EnsureHostAllowed(OAuthResource resource, string host)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (!IsHostAllowed(resource, host))
        {
            throw new TokenAudienceViolationException(resource.Id, host ?? string.Empty);
        }
    }

    /// <summary>
    /// Normalizes a host name for comparison: trims, removes one trailing dot, converts IDN labels
    /// to ASCII (punycode) with STD3 rules, and lower-cases. IP literals (optionally bracketed
    /// IPv6) are normalized to their canonical text form with an "ip:" prefix so that they can
    /// never compare equal to a DNS name.
    /// </summary>
    internal static bool TryNormalize(string? host, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var candidate = host.Trim();
        if (candidate.EndsWith('.'))
        {
            candidate = candidate[..^1];
        }

        if (candidate.Length == 0 || candidate.Length > MaxHostLength)
        {
            return false;
        }

        var unbracketed = candidate.StartsWith('[') && candidate.EndsWith(']') ? candidate[1..^1] : candidate;
        if (unbracketed.Contains(':', StringComparison.Ordinal) || IsDottedNumeric(unbracketed))
        {
            // Only syntactically complete addresses are treated as IP literals; anything else
            // containing ':' (such as "host:443") is not a valid host name.
            if (IPAddress.TryParse(unbracketed, out var address)
                && (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 || IsStrictIPv4(unbracketed)))
            {
                normalized = "ip:" + address.ToString();
                return true;
            }

            return false;
        }

        try
        {
            var idn = new IdnMapping { UseStd3AsciiRules = true, AllowUnassigned = false };
            normalized = idn.GetAscii(candidate).ToLowerInvariant();
            return normalized.Length is > 0 and <= MaxHostLength;
        }
        catch (ArgumentException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static bool IsDottedNumeric(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c) && c != '.')
            {
                return false;
            }
        }

        return true;
    }

    // IPAddress.TryParse accepts shorthand such as "1" or "1.2"; only dotted quads are IP literals here.
    private static bool IsStrictIPv4(string value)
    {
        var parts = value.Split('.');
        return parts.Length == 4 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }
}
