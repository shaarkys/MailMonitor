using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MailMonitor.Security.Text;

/// <summary>
/// The identifying data of a rejected server certificate as it is carried in a TLS failure detail (and in the
/// persisted last error shown by Diagnostics).
/// </summary>
/// <param name="Reason">Policy and chain errors (enum names only; no certificate data).</param>
/// <param name="Fingerprint">SHA-256 of the certificate as 32 colon-separated upper-case hex pairs.</param>
/// <param name="ValidFrom">Not-before in UTC, <c>yyyy-MM-dd HH:mm:ssZ</c>.</param>
/// <param name="ValidTo">Not-after in UTC, <c>yyyy-MM-dd HH:mm:ssZ</c>.</param>
/// <param name="Issuer">Issuer name (escaped; may be empty when the stored text was truncated).</param>
/// <param name="Subject">Subject name (escaped; may be empty when the stored text was truncated).</param>
public sealed record CertificateRejection(string Reason, string Fingerprint, string ValidFrom, string ValidTo, string Issuer, string Subject);

/// <summary>
/// Writes and reads the text form of a rejected server certificate. The subject and issuer are chosen by whoever
/// presents the certificate (a man in the middle included), so the format is built to be unambiguous: the fixed-format
/// fields (fingerprint, validity) come first and are matched by strict patterns, the names come last, and the
/// separator character <c>;</c> is escaped inside the names. A name can therefore never supply, replace or shadow
/// the fingerprint, the validity or the other name. Because the names are last, a length-limited copy of the text
/// still yields the fingerprint.
/// </summary>
public static partial class CertificateRejectionText
{
    /// <summary>Maximum length of each name before escaping of the separator.</summary>
    public const int MaxNameLength = 256;

    private const string Prefix = "The server certificate was rejected (";
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>Formats a rejection: <c>The server certificate was rejected (reason). SHA-256: ..; Valid from .. to ..; Issuer: ..; Subject: ..</c>.</summary>
    public static string Format(string reason, ReadOnlySpan<byte> sha256, DateTimeOffset notBefore, DateTimeOffset notAfter, string? issuer, string? subject)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (sha256.Length != 32)
        {
            throw new ArgumentException("A SHA-256 hash has 32 bytes.", nameof(sha256));
        }

        var builder = new StringBuilder(Prefix);
        builder.Append(SanitizeReason(reason));
        builder.Append("). SHA-256: ").Append(FormatFingerprint(sha256));
        builder.Append(CultureInfo.InvariantCulture, $"; Valid from {notBefore.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture)}Z");
        builder.Append(CultureInfo.InvariantCulture, $" to {notAfter.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture)}Z");
        builder.Append("; Issuer: ").Append(EscapeName(issuer));
        builder.Append("; Subject: ").Append(EscapeName(subject));
        return builder.ToString();
    }

    /// <summary>Formats a hash as colon-separated upper-case hex pairs.</summary>
    public static string FormatFingerprint(ReadOnlySpan<byte> hash)
    {
        var builder = new StringBuilder(hash.Length * 3);
        foreach (var b in hash)
        {
            if (builder.Length > 0)
            {
                builder.Append(':');
            }

            builder.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Reads a text written by <see cref="Format"/>. The text must start with the rejection prefix; anything else
    /// (another TLS error such as a missing STARTTLS, or text in an older format) yields false.
    /// </summary>
    public static bool TryParse(string? text, out CertificateRejection? rejection)
    {
        rejection = null;
        if (string.IsNullOrEmpty(text) || text.Length > 4096)
        {
            return false;
        }

        Match match;
        try
        {
            match = Pattern().Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        if (!match.Success)
        {
            return false;
        }

        rejection = new CertificateRejection(
            match.Groups["reason"].Value,
            match.Groups["sha"].Value,
            match.Groups["from"].Value,
            match.Groups["to"].Value,
            match.Groups["issuer"].Value,
            match.Groups["subject"].Value);
        return true;
    }

    private static string SanitizeReason(string reason)
    {
        // The reason is built from enum names, but it must never be able to close the parenthesis early.
        var cleaned = DisplayTextSanitizer.EscapeInvisible(reason, 200);
        return cleaned.Replace('(', '[').Replace(')', ']').Replace(';', ',');
    }

    private static string EscapeName(string? name) =>
        DisplayTextSanitizer.EscapeInvisible(name ?? string.Empty, MaxNameLength).Replace(";", "\\u003B", StringComparison.Ordinal);

    // Anchored at the start; fingerprint and validity have fixed shapes; names cannot contain ';'. The names are
    // optional, and a separator-free tail cut off mid-label is tolerated, so a truncated copy (persisted last error)
    // still parses.
    [GeneratedRegex(
        @"\AThe server certificate was rejected \((?<reason>[^()]*)\)\. SHA-256: (?<sha>(?:[0-9A-F]{2}:){31}[0-9A-F]{2}); Valid from (?<from>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z) to (?<to>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z)(?:; Issuer: (?<issuer>[^;]*)(?:; Subject: (?<subject>[^;]*)|;[^;]*)?|;[^;]*)?\u2026?\z",
        RegexOptions.CultureInvariant | RegexOptions.Singleline,
        matchTimeoutMilliseconds: 200)]
    private static partial Regex Pattern();
}
