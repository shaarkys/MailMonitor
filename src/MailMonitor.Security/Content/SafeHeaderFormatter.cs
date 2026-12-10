using System.Text;
using MailMonitor.Security.Text;

namespace MailMonitor.Security.Content;

/// <summary>
/// Formats raw header fields for the "view headers" dialog. Folded values are unfolded, control,
/// bidi and invisible characters are shown as visible escapes, each line is capped, and the number
/// of headers and total size are bounded so a hostile message cannot flood the dialog.
/// </summary>
public static class SafeHeaderFormatter
{
    /// <summary>Maximum characters per output line (RFC 5322 line limit).</summary>
    public const int MaxLineLength = 998;

    /// <summary>Maximum number of header fields shown.</summary>
    public const int MaxHeaders = 1000;

    /// <summary>Maximum total characters of the formatted block.</summary>
    public const int MaxTotalLength = 512 * 1024;

    private const int MaxFieldNameLength = 128;

    public static string Format(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var builder = new StringBuilder();
        var count = 0;
        foreach (var (field, value) in headers)
        {
            if (count == MaxHeaders)
            {
                builder.Append("[further headers omitted]\n");
                break;
            }

            var name = DisplayTextSanitizer.EscapeInvisible(string.IsNullOrEmpty(field) ? "(empty)" : field, MaxFieldNameLength);
            var line = name + ": " + DisplayTextSanitizer.EscapeInvisible(Unfold(Limit(value)), MaxLineLength);
            if (line.Length > MaxLineLength)
            {
                line = TruncateAtCharBoundary(line, MaxLineLength - 1) + "\u2026";
            }

            if (builder.Length + line.Length + 1 > MaxTotalLength)
            {
                builder.Append("[further headers omitted]\n");
                break;
            }

            builder.Append(line).Append('\n');
            count++;
        }

        return builder.ToString();
    }

    // Folding whitespace can only shrink the value, so a bounded prefix is enough for one line.
    private static string Limit(string? value) =>
        value is null ? string.Empty : value.Length > MaxLineLength * 4 ? value[..(MaxLineLength * 4)] : value;

    // RFC 5322 unfolding: CRLF (or bare LF/CR) followed by whitespace becomes the whitespace.
    private static string Unfold(string value)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n') < 0)
        {
            return value.Trim();
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\r' or '\n')
            {
                var next = i + 1 < value.Length ? value[i + 1] : '\0';
                if (c == '\r' && next == '\n')
                {
                    continue;
                }

                if (next is ' ' or '\t')
                {
                    continue;
                }

                // A bare line break not followed by whitespace is kept so it is shown escaped.
            }

            builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    private static string TruncateAtCharBoundary(string value, int length)
    {
        var cut = Math.Min(length, value.Length);
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return value[..cut];
    }
}
