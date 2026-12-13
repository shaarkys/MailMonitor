using System.Globalization;
using System.Text;
using MailMonitor.Core.Import;

namespace MailMonitor.Infrastructure.Import.PopMan;

/// <summary>Decoded text of a legacy (ANSI) PopMan file.</summary>
internal sealed record DecodedText(string Text, Encoding Encoding, ImportNotice Notice);

/// <summary>Encoding selection for PopMan files (popman.md §3.4 rule 2, §6.1, §6.4).</summary>
internal static class PopManTextDecoder
{
    private const int FallbackCodePage = 1252;

    /// <summary>
    /// <c>PopMan.ini</c> and sender lists: UTF-8 with BOM; otherwise UTF-8 when the bytes are valid UTF-8 and contain
    /// non-ASCII; otherwise the Windows ANSI code page (Windows-1252 elsewhere). An override wins.
    /// </summary>
    public static DecodedText DecodeAnsiFile(byte[] bytes, int? codePageOverride)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (codePageOverride is { } codePage)
        {
            var encoding = GetLegacyEncoding(codePage);
            return new DecodedText(encoding.GetString(bytes), encoding, CodePageNotice(encoding));
        }

        if (HasUtf8Bom(bytes))
        {
            return new DecodedText(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), Encoding.UTF8, ImportNotice.Info(ImportNoticeCodes.SourceEncodingUtf8));
        }

        if (bytes.Any(b => b >= 0x80) && TryDecodeStrictUtf8(bytes, out var utf8))
        {
            return new DecodedText(utf8, Encoding.UTF8, ImportNotice.Warning(ImportNoticeCodes.SourceEncodingUtf8Detected));
        }

        var ansi = GetAnsiEncoding();
        return new DecodedText(ansi.GetString(bytes), ansi, CodePageNotice(ansi));
    }

    /// <summary>
    /// <c>Rules.txt</c>: UTF-8 when it starts with a BOM; otherwise each byte is one character (ISO-8859-1), as PopMan
    /// 1.3.18 reads it (popman.md §6.1).
    /// </summary>
    public static string DecodeRulesFile(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return HasUtf8Bom(bytes) ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3) : Encoding.Latin1.GetString(bytes);
    }

    /// <summary>The encoding for a manually chosen code page.</summary>
    /// <exception cref="ImportSourceException">The code page is not one of the supported legacy code pages.</exception>
    public static Encoding GetLegacyEncoding(int codePage)
    {
        if (!ImportReadOptions.SupportedLegacyCodePages.Contains(codePage))
        {
            throw new ImportSourceException(ImportNoticeCodes.SourceEncodingCodePage, "The selected code page is not supported for import.");
        }

        return CodePagesEncodingProvider.Instance.GetEncoding(codePage)
            ?? throw new ImportSourceException(ImportNoticeCodes.SourceEncodingCodePage, "The selected code page is not available.");
    }

    public static bool ContainsNul(byte[] bytes) => Array.IndexOf(bytes, (byte)0) >= 0;

    private static ImportNotice CodePageNotice(Encoding encoding) =>
        ImportNotice.Info(ImportNoticeCodes.SourceEncodingCodePage, encoding.CodePage.ToString(CultureInfo.InvariantCulture));

    private static bool HasUtf8Bom(byte[] bytes) => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static bool TryDecodeStrictUtf8(byte[] bytes, out string text)
    {
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    /// <summary>The process ANSI code page on Windows (code page 0 of the code-pages provider); Windows-1252 elsewhere.</summary>
    private static Encoding GetAnsiEncoding()
    {
        if (OperatingSystem.IsWindows())
        {
            var system = CodePagesEncodingProvider.Instance.GetEncoding(0);
            if (system is not null && system.CodePage != Encoding.UTF8.CodePage)
            {
                return system;
            }
        }

        return CodePagesEncodingProvider.Instance.GetEncoding(FallbackCodePage) ?? Encoding.Latin1;
    }
}

/// <summary>
/// Parser for PopMan's INI grammar (popman.md §3.2, normative rules §3.4): section header up to the first <c>]</c>
/// with a backslash key path, each header creating a separate node; <c>name=value</c> with the name up to the first
/// <c>=</c> and the value verbatim; no comments; values before any section go to the root.
/// </summary>
internal static class PopManIniParser
{
    public static PopManSettings Parse(string text, List<ImportNotice> notices)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(notices);

        var root = new PopManKey(string.Empty);
        var current = root;
        var nonCrlf = false;
        var valueCount = 0;
        var limitReported = false;

        foreach (var line in SplitLines(text, ref nonCrlf))
        {
            var content = line.TrimStart(' ', '\t');
            if (content.Length == 0)
            {
                continue;
            }

            if (content[0] == '[')
            {
                var end = content.IndexOf(']', StringComparison.Ordinal);
                var name = end < 0 ? content[1..] : content[1..end];
                if (name.Length == 0)
                {
                    continue;
                }

                current = CreateSection(root, name);
                continue;
            }

            var equals = content.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            if (++valueCount > ImportLimits.MaxSettingsKeys)
            {
                if (!limitReported)
                {
                    notices.Add(ImportNotice.Warning(ImportNoticeCodes.SourceLimitExceeded, "values"));
                    limitReported = true;
                }

                continue;
            }

            current.SetValue(new PopManValue(content[..equals], content[(equals + 1)..], null));
        }

        if (nonCrlf)
        {
            notices.Add(ImportNotice.Info(ImportNoticeCodes.SourceLineEndingsNotCrlf));
        }

        return new PopManSettings(root, valueNamesCaseSensitive: true);
    }

    /// <summary>The intermediate path segments are shared; the last segment always gets a new node.</summary>
    private static PopManKey CreateSection(PopManKey root, string path)
    {
        var segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return root;
        }

        var node = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            node = node.GetOrAddChild(segments[i]);
        }

        return node.AddChild(segments[^1]);
    }

    private static List<string> SplitLines(string text, ref bool nonCrlf)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                lines.Add(text[start..i]);
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
                else
                {
                    nonCrlf = true;
                }

                start = i + 1;
            }
            else if (c == '\n')
            {
                nonCrlf = true;
                lines.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }
}
