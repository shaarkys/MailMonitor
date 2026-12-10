using System.Globalization;
using System.Text;

namespace MailMonitor.Security.Text;

/// <summary>
/// Neutralizes characters in untrusted text (mail headers, bodies, file names, URLs) that can
/// disguise what the user sees: bidirectional overrides/isolates, zero-width and other invisible
/// formatting characters, and control characters (threat model T-MAIL-3).
/// </summary>
public static class DisplayTextSanitizer
{
    /// <summary>
    /// True for bidi embedding/override/isolate controls (U+202A-U+202E, U+2066-U+2069), directional
    /// and zero-width marks (U+200B-U+200F, U+061C), word joiner and invisible operators
    /// (U+2060-U+2064), the Mongolian vowel separator (U+180E) and the BOM/ZWNBSP (U+FEFF).
    /// </summary>
    public static bool IsBidiOrInvisible(char c) =>
        c is (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069')
            or (>= '\u200B' and <= '\u200F')
            or (>= '\u2060' and <= '\u2064')
            or '\u061C'
            or '\u180E'
            or '\uFEFF';

    /// <summary>True for C0 controls, DEL and C1 controls.</summary>
    public static bool IsControl(char c) => c < ' ' || (c >= '\u007F' && c <= '\u009F');

    /// <summary>True when <paramref name="text"/> contains any character matched by <see cref="IsBidiOrInvisible"/>.</summary>
    public static bool ContainsBidiOrInvisible(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (IsBidiOrInvisible(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes bidi/invisible characters and control characters for multi-line display. Tabs and
    /// line feeds are kept; CR LF and lone CR become LF. The result is capped at
    /// <paramref name="maxLength"/> characters.
    /// </summary>
    public static string CleanMultiline(string? text, int maxLength = int.MaxValue) =>
        Clean(text, singleLine: false, maxLength, out _);

    /// <summary>
    /// Removes bidi/invisible and control characters and collapses all whitespace runs (including
    /// line breaks and tabs) into single spaces, for single-line fields such as subjects and names.
    /// </summary>
    public static string CleanSingleLine(string? text, int maxLength = int.MaxValue) =>
        Clean(text, singleLine: true, maxLength, out _);

    /// <summary>Like <see cref="CleanMultiline(string?, int)"/> but reports whether the output was cut.</summary>
    public static string CleanMultiline(string? text, int maxLength, out bool truncated) =>
        Clean(text, singleLine: false, maxLength, out truncated);

    /// <summary>
    /// Replaces bidi/invisible and control characters with visible escapes (for example
    /// <c>\u202E</c>) so that the user can see that they were present. Used for URLs, header
    /// dialogs and original attachment names. Output is capped at <paramref name="maxLength"/>.
    /// </summary>
    public static string EscapeInvisible(string? text, int maxLength = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var c in text)
        {
            if (builder.Length >= maxLength)
            {
                return AppendEllipsis(builder, maxLength);
            }

            if (IsBidiOrInvisible(c) || IsControl(c))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.Length > maxLength ? AppendEllipsis(builder, maxLength) : builder.ToString();
    }

    private static string Clean(string? text, bool singleLine, int maxLength, out bool truncated)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        truncated = false;
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxLength == int.MaxValue ? text.Length : maxLength));
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (IsBidiOrInvisible(c))
            {
                continue;
            }

            if (singleLine)
            {
                if (char.IsWhiteSpace(c) || IsControl(c))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (pendingSpace)
                {
                    if (!TryAppend(builder, ' ', maxLength))
                    {
                        truncated = true;
                        break;
                    }

                    pendingSpace = false;
                }
            }
            else
            {
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        continue;
                    }

                    c = '\n';
                }
                else if (c != '\n' && c != '\t' && IsControl(c))
                {
                    continue;
                }
            }

            if (!TryAppend(builder, c, maxLength))
            {
                truncated = true;
                break;
            }
        }

        // Never leave a dangling high surrogate after truncation.
        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    private static bool TryAppend(StringBuilder builder, char c, int maxLength)
    {
        if (builder.Length >= maxLength)
        {
            return false;
        }

        builder.Append(c);
        return true;
    }

    private static string AppendEllipsis(StringBuilder builder, int maxLength)
    {
        builder.Length = Math.Max(0, maxLength - 1);
        if (builder.Length > 0 && char.IsHighSurrogate(builder[^1]))
        {
            builder.Length--;
        }

        builder.Append('\u2026');
        return builder.ToString();
    }
}
