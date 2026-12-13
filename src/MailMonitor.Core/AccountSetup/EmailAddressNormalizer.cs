using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;

namespace MailMonitor.Core.AccountSetup;

/// <summary>A syntactically valid address with its domain in lower-case ASCII (punycode).</summary>
public sealed record NormalizedEmailAddress(string LocalPart, string Domain)
{
    public string Address => LocalPart + "@" + Domain;

    public override string ToString() => Address;
}

/// <summary>
/// Conservative validation and normalization of e-mail addresses and DNS host names for account
/// setup. It accepts the dot-atom form used by real mailboxes (RFC 5322 section 3.4.1, with UTF-8
/// local parts per RFC 6532), converts internationalized domains to ASCII with <see cref="IdnMapping"/>
/// (UseStd3AsciiRules), and rejects IP literals, quoted local parts, comments and control characters.
/// </summary>
public static class EmailAddressNormalizer
{
    public const int MaxAddressLength = 254;
    public const int MaxLocalPartLength = 64;
    public const int MaxHostNameLength = 253;
    private const int MaxLabelLength = 63;

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true, AllowUnassigned = false };

    /// <summary>Validates and normalizes an address. Returns false for anything malformed.</summary>
    public static bool TryNormalize(string? input, [NotNullWhen(true)] out NormalizedEmailAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length > MaxAddressLength)
        {
            return false;
        }

        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return false;
        }

        var local = trimmed[..at];
        if (!IsValidLocalPart(local) || !TryNormalizeHostName(trimmed[(at + 1)..], out var domain))
        {
            return false;
        }

        if (local.Length + 1 + domain.Length > MaxAddressLength)
        {
            return false;
        }

        address = new NormalizedEmailAddress(local, domain);
        return true;
    }

    /// <summary>
    /// Validates a DNS host name (also used for server names from presets, autoconfig and DNS):
    /// at least two labels, LDH characters after IDN conversion, no IP addresses, no user info or
    /// port. Returns the lower-case ASCII form without a trailing dot.
    /// </summary>
    public static bool TryNormalizeHostName(string? input, [NotNullWhen(true)] out string? asciiHostName)
    {
        asciiHostName = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var host = input.Trim();
        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        // Generous pre-IDN bound (Unicode labels are shorter than their punycode form); the ASCII form is checked below.
        if (host.Length == 0 || host.Length > MaxHostNameLength * 4)
        {
            return false;
        }

        foreach (var c in host)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '/' or '\\' or ':' or '[' or ']' or '%' or '?' or '#')
            {
                return false;
            }
        }

        if (IPAddress.TryParse(host, out _))
        {
            return false;
        }

        string ascii;
        try
        {
            ascii = Idn.GetAscii(host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (ascii.Length > MaxHostNameLength)
        {
            return false;
        }

        var labels = ascii.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }

        foreach (var label in labels)
        {
            if (label.Length is 0 or > MaxLabelLength || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (var c in label)
            {
                if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c == '-'))
                {
                    return false;
                }
            }
        }

        // A purely numeric top-level label is never a real TLD and indicates an IP-like value ("10.0.0").
        if (labels[^1].All(char.IsAsciiDigit))
        {
            return false;
        }

        asciiHostName = ascii;
        return true;
    }

    /// <summary>True when <paramref name="host"/> equals <paramref name="domain"/> or is a sub-domain of it (both ASCII lower case).</summary>
    public static bool IsSameOrSubdomain(string host, string domain)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(domain);
        return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidLocalPart(string local)
    {
        if (local.Length is 0 or > MaxLocalPartLength || local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in local)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '(' or ')' or ',' or ':' or ';' or '<' or '>' or '@' or '[' or '\\' or ']')
            {
                return false;
            }
        }

        return true;
    }
}
