using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MailMonitor.Security.Text;

namespace MailMonitor.Security.Links;

/// <summary>
/// Classifies links found in untrusted mail without any network access (threat model T-MAIL-3).
/// Only http and https links can be opened. <c>mailto:</c> links are reported with
/// <see cref="LinkVerdict.Block"/> and <see cref="LinkRisk.DisallowedScheme"/>: the address may be
/// displayed (escaped) but the application never hands mailto: URIs to the OS, because that would
/// launch an arbitrary registered handler. Every other scheme (javascript:, data:, file:,
/// vbscript:, ms-*:, search-ms:, custom handlers) is blocked as well.
/// </summary>
public sealed partial class LinkInspector
{
    /// <summary>Hrefs longer than this are flagged <see cref="LinkRisk.ExcessiveLength"/>.</summary>
    public const int LongUrlThreshold = 2048;

    /// <summary>Hrefs longer than this are not parsed at all and are blocked.</summary>
    public const int MaxUrlLength = 32768;

    private const int MaxSafeDisplayLength = 2048;

    /// <summary>Longer display text is not read completely and counts as a mismatch.</summary>
    internal const int MaxDisplayTextScanLength = 4096;

    private const LinkRisk BlockingRisks =
        LinkRisk.DisallowedScheme | LinkRisk.Malformed | LinkRisk.EmbeddedCredentials;

    /// <summary>Inspects <paramref name="href"/>; <paramref name="displayText"/> is the text the sender showed for it.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Instance API so the inspector can be injected and substituted; it is registered as a DI singleton.")]
    public LinkInspection Inspect(string href, string? displayText)
    {
        var risks = LinkRisk.None;
        if (DisplayTextSanitizer.ContainsBidiOrInvisible(href) || DisplayTextSanitizer.ContainsBidiOrInvisible(displayText))
        {
            risks |= LinkRisk.BidiOrInvisibleCharacters;
        }

        if (string.IsNullOrWhiteSpace(href))
        {
            return Blocked(risks | LinkRisk.Malformed, string.Empty, href ?? string.Empty);
        }

        if (href.Length > MaxUrlLength)
        {
            return Blocked(risks | LinkRisk.Malformed | LinkRisk.ExcessiveLength, string.Empty, href);
        }

        if (href.Length > LongUrlThreshold)
        {
            risks |= LinkRisk.ExcessiveLength;
        }

        // Browsers strip leading/trailing C0 controls and spaces and remove tabs and newlines
        // anywhere ("java\nscript:"); normalize the same way so the scheme check cannot be evaded.
        var normalizedHref = RemoveTabsAndNewlines(href).Trim(EdgeChars);
        var scheme = TryGetScheme(normalizedHref);
        if (scheme is null)
        {
            return Blocked(risks | LinkRisk.Malformed, string.Empty, normalizedHref);
        }

        if (scheme is not ("http" or "https"))
        {
            return Blocked(risks | LinkRisk.DisallowedScheme, scheme, normalizedHref);
        }

        if (risks.HasFlag(LinkRisk.BidiOrInvisibleCharacters) && DisplayTextSanitizer.ContainsBidiOrInvisible(normalizedHref))
        {
            // Invisible characters inside the URL itself are never legitimate; refuse to open.
            return Blocked(risks | LinkRisk.Malformed, scheme, normalizedHref);
        }

        if (!Uri.TryCreate(normalizedHref, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host)
            || !TryGetHostForms(uri, out var asciiHost, out var unicodeHost, out var isIp))
        {
            return Blocked(risks | LinkRisk.Malformed, scheme, normalizedHref);
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            risks |= LinkRisk.EmbeddedCredentials;
        }

        if (isIp)
        {
            risks |= LinkRisk.IpAddressHost;
        }
        else
        {
            if (unicodeHost.Any(c => c > '\u007F'))
            {
                risks |= LinkRisk.InternationalizedHost;
            }

            if (ContainsPunycodeLabel(ExtractRawHost(normalizedHref)))
            {
                risks |= LinkRisk.PunycodeHost;
            }

            if (HasMixedScriptLabel(unicodeHost))
            {
                risks |= LinkRisk.MixedScriptHost;
            }
        }

        if (!uri.IsDefaultPort)
        {
            risks |= LinkRisk.NonDefaultPort;
        }

        if (DisplayTextMismatches(displayText, asciiHost))
        {
            risks |= LinkRisk.DisplayTextMismatch;
        }

        var safeDisplay = BuildSafeDisplayUrl(uri, asciiHost);
        var verdict = (risks & BlockingRisks) != 0 ? LinkVerdict.Block
            : risks == LinkRisk.None ? LinkVerdict.Allowed
            : LinkVerdict.Warn;

        return new LinkInspection
        {
            Uri = verdict == LinkVerdict.Block ? null : uri,
            Verdict = verdict,
            Risks = risks,
            Scheme = scheme,
            DisplayHostAscii = asciiHost,
            DisplayHostUnicode = DisplayTextSanitizer.EscapeInvisible(unicodeHost, 255),
            SafeDisplayUrl = safeDisplay,
        };
    }

    private static LinkInspection Blocked(LinkRisk risks, string scheme, string rawHref) => new()
    {
        Uri = null,
        Verdict = LinkVerdict.Block,
        Risks = risks,
        Scheme = scheme,
        SafeDisplayUrl = DisplayTextSanitizer.EscapeInvisible(rawHref, MaxSafeDisplayLength),
    };

    // C0 controls and space, which browsers strip from both ends of a URL.
    private static readonly char[] EdgeChars = Enumerable.Range(0, 33).Select(i => (char)i).ToArray();

    private static string RemoveTabsAndNewlines(string value) =>
        value.AsSpan().IndexOfAny('\t', '\r', '\n') < 0
            ? value
            : value.Replace("\t", string.Empty, StringComparison.Ordinal)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static string? TryGetScheme(string href)
    {
        Match match;
        try
        {
            match = SchemeRegex().Match(href);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        return match.Success ? match.Groups["scheme"].Value.ToLowerInvariant() : null;
    }

    private static bool TryGetHostForms(Uri uri, out string asciiHost, out string unicodeHost, out bool isIp)
    {
        asciiHost = string.Empty;
        unicodeHost = string.Empty;
        isIp = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        if (isIp)
        {
            asciiHost = uri.Host;
            unicodeHost = uri.Host;
            return true;
        }

        if (uri.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (host.Length == 0)
        {
            return false;
        }

        // Numeric-only hosts ("3232235777", "0x7f.1") are alternative IP spellings.
        if (host.All(c => char.IsAsciiDigit(c) || c == '.' || c == 'x' || c == 'X' || char.IsAsciiHexDigit(c))
            && host.Split('.').All(label => label.Length > 0 && (label.All(char.IsAsciiDigit) || label.StartsWith("0x", StringComparison.OrdinalIgnoreCase))))
        {
            isIp = true;
            asciiHost = host;
            unicodeHost = host;
            return true;
        }

        try
        {
            var idn = new IdnMapping();
            asciiHost = idn.GetAscii(host).ToLowerInvariant();
            unicodeHost = idn.GetUnicode(asciiHost);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string ExtractRawHost(string href)
    {
        var afterScheme = href.IndexOf("//", StringComparison.Ordinal);
        if (afterScheme < 0)
        {
            return string.Empty;
        }

        var authority = href[(afterScheme + 2)..];
        var end = authority.IndexOfAny(['/', '?', '#', '\\']);
        if (end >= 0)
        {
            authority = authority[..end];
        }

        var at = authority.LastIndexOf('@');
        return at >= 0 ? authority[(at + 1)..] : authority;
    }

    private static bool ContainsPunycodeLabel(string host) =>
        host.Split('.').Any(label => label.StartsWith("xn--", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Heuristic homograph check: a single label containing Latin letters together with Cyrillic
    /// or Greek letters. Whole-script confusables (an all-Cyrillic label) are reported only as
    /// <see cref="LinkRisk.InternationalizedHost"/>.
    /// </summary>
    internal static bool HasMixedScriptLabel(string unicodeHost)
    {
        foreach (var label in unicodeHost.Split('.'))
        {
            bool latin = false, cyrillic = false, greek = false;
            foreach (var c in label)
            {
                if (!char.IsLetter(c))
                {
                    continue;
                }

                if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '\u00C0' and <= '\u024F') or (>= '\u1E00' and <= '\u1EFF'))
                {
                    latin = true;
                }
                else if (c is (>= '\u0400' and <= '\u052F') or (>= '\u2DE0' and <= '\u2DFF') or (>= '\uA640' and <= '\uA69F'))
                {
                    cyrillic = true;
                }
                else if (c is (>= '\u0370' and <= '\u03FF') or (>= '\u1F00' and <= '\u1FFF'))
                {
                    greek = true;
                }
            }

            if (latin && (cyrillic || greek))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DisplayTextMismatches(string? displayText, string asciiHost)
    {
        if (string.IsNullOrWhiteSpace(displayText))
        {
            return false;
        }

        var cleaned = DisplayTextSanitizer.CleanSingleLine(displayText, MaxDisplayTextScanLength + 1);
        if (cleaned.Length > MaxDisplayTextScanLength)
        {
            return true;
        }

        MatchCollection matches;
        try
        {
            matches = DisplayDomainRegex().Matches(cleaned);
            _ = matches.Count; // Forces evaluation inside the try so a timeout is handled here.
        }
        catch (RegexMatchTimeoutException)
        {
            // Treat text we cannot analyze in time as suspicious rather than failing the inspection.
            return true;
        }

        foreach (Match match in matches)
        {
            var candidate = match.Groups["host"].Value.TrimEnd('.');
            string displayHost;
            try
            {
                displayHost = new IdnMapping().GetAscii(candidate).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                return true;
            }

            if (!HostsEquivalent(displayHost, asciiHost))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HostsEquivalent(string displayHost, string realHost) =>
        string.Equals(displayHost, realHost, StringComparison.Ordinal)
        || string.Equals("www." + displayHost, realHost, StringComparison.Ordinal)
        || string.Equals(displayHost, "www." + realHost, StringComparison.Ordinal);

    private static string BuildSafeDisplayUrl(Uri uri, string asciiHost)
    {
        var builder = new StringBuilder();
        builder.Append(uri.Scheme).Append("://");
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            builder.Append("[credentials]@");
        }

        builder.Append(uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : asciiHost);
        if (!uri.IsDefaultPort)
        {
            builder.Append(':').Append(uri.Port.ToString(CultureInfo.InvariantCulture));
        }

        builder.Append(uri.PathAndQuery).Append(uri.Fragment);
        return DisplayTextSanitizer.EscapeInvisible(builder.ToString(), MaxSafeDisplayLength);
    }

    [GeneratedRegex(@"^(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*):", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 100)]
    private static partial Regex SchemeRegex();

    // A domain-looking token: optional scheme, labels separated by dots, alphabetic TLD.
    [GeneratedRegex(
        @"(?:(?<![\w.\-])(?:[A-Za-z][A-Za-z0-9+.\-]*://)?)(?<host>(?:[\p{L}\p{N}](?:[\p{L}\p{N}\-]{0,61}[\p{L}\p{N}])?\.)+(?:[\p{L}]{2,63}|xn--[a-z0-9\-]{1,59}))(?![\w\-])",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase,
        250)]
    private static partial Regex DisplayDomainRegex();
}
