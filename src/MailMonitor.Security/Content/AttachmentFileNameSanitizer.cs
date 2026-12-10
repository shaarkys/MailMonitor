using System.Text;
using MailMonitor.Security.Text;

namespace MailMonitor.Security.Content;

/// <summary>
/// Turns an untrusted attachment or export file name into a single safe file-name component
/// (threat model T-MAIL-5). The result never contains directory separators, drive or UNC
/// prefixes, ".." segments, alternate-data-stream syntax, characters invalid on Windows,
/// control/bidi characters, Windows reserved device names or trailing dots/spaces. Callers must
/// still combine it with a user-chosen directory and verify the final full path.
/// </summary>
public static class AttachmentFileNameSanitizer
{
    /// <summary>Maximum length of a sanitized name, including the extension.</summary>
    public const int MaxLength = 120;

    /// <summary>Name used when nothing usable remains.</summary>
    public const string FallbackName = "attachment.bin";

    private const string FallbackEmlName = "message.eml";
    private const int MaxExtensionLength = 16;
    private const int MaxSubjectStemLength = 100;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>Sanitizes <paramref name="name"/>; returns <see cref="FallbackName"/> when nothing usable remains.</summary>
    public static string Sanitize(string? name) => SanitizeCore(name) ?? FallbackName;

    /// <summary>Suggests a safe "&lt;subject&gt;.eml" file name for exporting a message.</summary>
    public static string SuggestEmlFileName(string? subject)
    {
        var stem = DisplayTextSanitizer.CleanSingleLine(subject, MaxSubjectStemLength * 2);
        if (stem.Length > MaxSubjectStemLength)
        {
            stem = TruncateAtCharBoundary(stem, MaxSubjectStemLength);
        }

        // Separators in a subject are not paths; neutralize them before the generic rules run so
        // "Re: a/b" keeps its words instead of being cut to the last segment.
        var flattened = new StringBuilder(stem.Length);
        foreach (var c in stem)
        {
            flattened.Append(c is '/' or '\\' or ':' ? '_' : c);
        }

        var sanitizedStem = SanitizeCore(flattened.ToString());
        return sanitizedStem is null ? FallbackEmlName : SanitizeCore(sanitizedStem + ".eml") ?? FallbackEmlName;
    }

    private static string? SanitizeCore(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = name.Length > 4096 ? name[..4096] : name;
        try
        {
            value = value.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Invalid UTF-16 (lone surrogates); continue with the raw value, which is filtered below.
        }

        value = RemoveUnsafeCharacters(value);

        // Keep only the last path component, whatever separator the sender used.
        var lastSeparator = value.LastIndexOfAny(['/', '\\']);
        if (lastSeparator >= 0)
        {
            value = value[(lastSeparator + 1)..];
        }

        // Drive-relative prefix ("C:evil.exe") and NTFS alternate data streams ("a.txt:stream").
        if (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':')
        {
            value = value[2..];
        }

        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            value = value[..colon];
        }

        value = ReplaceInvalidCharacters(value);
        value = CollapseWhitespace(value).Trim(' ', '.');
        if (value.Length == 0)
        {
            return null;
        }

        value = CapLength(value);
        value = value.TrimEnd(' ', '.');
        if (value.Length == 0)
        {
            return null;
        }

        var dot = value.IndexOf('.', StringComparison.Ordinal);
        var baseName = (dot >= 0 ? value[..dot] : value).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(baseName))
        {
            value = "_" + value;
        }

        return value;
    }

    private static string RemoveUnsafeCharacters(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (DisplayTextSanitizer.IsBidiOrInvisible(c) || DisplayTextSanitizer.IsControl(c))
            {
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder.Append(c).Append(value[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string ReplaceInvalidCharacters(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(c is '<' or '>' or '"' or '|' or '?' or '*' or ':' ? '_' : c);
        }

        return builder.ToString();
    }

    private static string CollapseWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var previousWasSpace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWasSpace)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
            }
            else
            {
                builder.Append(c);
                previousWasSpace = false;
            }
        }

        return builder.ToString();
    }

    private static string CapLength(string value)
    {
        if (value.Length <= MaxLength)
        {
            return value;
        }

        var lastDot = value.LastIndexOf('.');
        var extension = lastDot > 0 && value.Length - lastDot <= MaxExtensionLength ? value[lastDot..] : string.Empty;
        var stem = extension.Length > 0 ? value[..lastDot] : value;
        stem = TruncateAtCharBoundary(stem, MaxLength - extension.Length).TrimEnd(' ', '.');
        return stem + extension;
    }

    private static string TruncateAtCharBoundary(string value, int length)
    {
        if (value.Length <= length)
        {
            return value;
        }

        var cut = length;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return value[..cut];
    }
}
