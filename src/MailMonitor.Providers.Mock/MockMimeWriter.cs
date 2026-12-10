using System.Globalization;
using System.Net;
using System.Text;

namespace MailMonitor.Providers.Mock;

/// <summary>Generated RFC 5322 source of a synthetic message and its unfolded header fields.</summary>
internal sealed record MockMimeMessage(byte[] Content, IReadOnlyList<KeyValuePair<string, string>> Headers);

/// <summary>
/// Builds a valid RFC 5322 / MIME message (CRLF line endings, RFC 2047 encoded words, base64 bodies):
/// multipart/alternative with text/plain and text/html parts, wrapped in multipart/mixed when the
/// message has an attachment. Hostile messages deliberately contain a remote tracking image, a link
/// whose text differs from its target and an attachment with a path-traversal file name, so the safe
/// preview can be exercised.
/// </summary>
internal static class MockMimeWriter
{
    public const string TrackingPixelUrl = "https://tracker.example.invalid/pixel.gif";
    public const string DeceptiveLinkHref = "https://login.example-bank.invalid/verify";
    public const string DeceptiveLinkText = "https://www.example.com/account";
    public const string HostileAttachmentName = "..\\..\\evil.exe";

    private const string Crlf = "\r\n";

    /// <summary>Maximum UTF-8 bytes per encoded word; keeps each word below the 75-character limit.</summary>
    private const int EncodedWordChunkBytes = 30;

    public static MockMimeMessage Build(MockMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var boundarySuffix = ((uint)message.ContentSeed).ToString("x8", CultureInfo.InvariantCulture);
        var alternativeBoundary = "=_alt_" + boundarySuffix;
        var mixedBoundary = "=_mix_" + boundarySuffix;

        var headers = new List<KeyValuePair<string, string>>
        {
            new("From", FormatAddress(message.From.DisplayName, message.From.Address)),
            new("To", FormatAddress(message.To.DisplayName, message.To.Address)),
            new("Subject", EncodeHeaderText(message.Subject)),
            new("Date", message.ReceivedUtc.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture)),
            new("Message-ID", InternetMessageId(message)),
            new("MIME-Version", "1.0"),
            new("X-Mailer", "MailMonitor mock provider"),
        };

        if (message.Kind == MockContentKind.Newsletter)
        {
            headers.Add(new("List-Unsubscribe", "<https://news.example.com/unsubscribe>"));
        }

        headers.Add(new("Content-Type", message.HasAttachment
            ? $"multipart/mixed; boundary=\"{mixedBoundary}\""
            : $"multipart/alternative; boundary=\"{alternativeBoundary}\""));

        var builder = new StringBuilder(4096);
        foreach (var (name, value) in headers)
        {
            builder.Append(name).Append(": ").Append(value).Append(Crlf);
        }

        builder.Append(Crlf);

        if (message.HasAttachment)
        {
            builder.Append("This is a multi-part message in MIME format.").Append(Crlf);
            builder.Append("--").Append(mixedBoundary).Append(Crlf);
            builder.Append("Content-Type: multipart/alternative; boundary=\"").Append(alternativeBoundary).Append('"').Append(Crlf);
            builder.Append(Crlf);
            AppendAlternative(builder, message, alternativeBoundary);
            builder.Append(Crlf);
            AppendAttachment(builder, message, mixedBoundary);
            builder.Append("--").Append(mixedBoundary).Append("--").Append(Crlf);
        }
        else
        {
            AppendAlternative(builder, message, alternativeBoundary);
        }

        // Header values contain only ASCII (non-ASCII text is RFC 2047 encoded) and bodies are base64.
        return new MockMimeMessage(Encoding.ASCII.GetBytes(builder.ToString()), headers);
    }

    public static string InternetMessageId(MockMessage message) =>
        string.Create(CultureInfo.InvariantCulture, $"<{message.Id}.{(uint)message.ContentSeed:x8}@mock.example.invalid>");

    private static void AppendAlternative(StringBuilder builder, MockMessage message, string boundary)
    {
        builder.Append("--").Append(boundary).Append(Crlf);
        AppendBase64Part(builder, "text/plain; charset=utf-8", null, Encoding.UTF8.GetBytes(PlainText(message)));
        builder.Append("--").Append(boundary).Append(Crlf);
        AppendBase64Part(builder, "text/html; charset=utf-8", null, Encoding.UTF8.GetBytes(Html(message)));
        builder.Append("--").Append(boundary).Append("--").Append(Crlf);
    }

    private static void AppendAttachment(StringBuilder builder, MockMessage message, string boundary)
    {
        string fileName;
        byte[] payload;
        if (message.IsHostile)
        {
            fileName = HostileAttachmentName;
            payload = FillerBytes("This is not a real program. It exists to test safe attachment handling.\r\n", message.AttachmentBytes);
        }
        else
        {
            fileName = string.Create(CultureInfo.InvariantCulture, $"notes-{message.Number}.txt");
            payload = FillerBytes("Synthetic attachment content of the mock mail provider.\r\n", message.AttachmentBytes);
        }

        var quotedName = QuoteString(fileName);
        builder.Append("--").Append(boundary).Append(Crlf);
        AppendBase64Part(
            builder,
            message.IsHostile ? $"application/octet-stream; name={quotedName}" : $"text/plain; charset=us-ascii; name={quotedName}",
            $"attachment; filename={quotedName}",
            payload);
    }

    private static void AppendBase64Part(StringBuilder builder, string contentType, string? disposition, byte[] payload)
    {
        builder.Append("Content-Type: ").Append(contentType).Append(Crlf);
        builder.Append("Content-Transfer-Encoding: base64").Append(Crlf);
        if (disposition is not null)
        {
            builder.Append("Content-Disposition: ").Append(disposition).Append(Crlf);
        }

        builder.Append(Crlf);
        builder.Append(Convert.ToBase64String(payload, Base64FormattingOptions.InsertLineBreaks)).Append(Crlf);
    }

    private static string PlainText(MockMessage message)
    {
        var text = new StringBuilder();
        text.Append("Hello,").Append(Crlf).Append(Crlf);
        foreach (var paragraph in MockMessageGenerator.BodyParagraphs(message))
        {
            text.Append(paragraph).Append(Crlf).Append(Crlf);
        }

        if (message.IsHostile)
        {
            text.Append("Verify your account now: ").Append(DeceptiveLinkHref).Append(Crlf).Append(Crlf);
        }

        text.Append("-- ").Append(Crlf).Append(message.From.DisplayName).Append(Crlf);
        return text.ToString();
    }

    private static string Html(MockMessage message)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>").Append(Crlf)
            .Append("<html><head><meta charset=\"utf-8\"><title>")
            .Append(WebUtility.HtmlEncode(message.Subject))
            .Append("</title></head><body>").Append(Crlf)
            .Append("<p>Hello,</p>").Append(Crlf);

        foreach (var paragraph in MockMessageGenerator.BodyParagraphs(message))
        {
            html.Append("<p>").Append(WebUtility.HtmlEncode(paragraph)).Append("</p>").Append(Crlf);
        }

        if (message.IsHostile)
        {
            html.Append("<p><strong>Your account will be suspended.</strong> Verify it here: <a href=\"")
                .Append(DeceptiveLinkHref)
                .Append("\">")
                .Append(DeceptiveLinkText)
                .Append("</a></p>").Append(Crlf)
                .Append("<img src=\"")
                .Append(TrackingPixelUrl)
                .Append("?id=")
                .Append(WebUtility.UrlEncode(message.Id))
                .Append("\" width=\"1\" height=\"1\" alt=\"\">").Append(Crlf);
        }

        html.Append("<p>-- <br>").Append(WebUtility.HtmlEncode(message.From.DisplayName ?? string.Empty)).Append("</p>").Append(Crlf)
            .Append("</body></html>").Append(Crlf);
        return html.ToString();
    }

    private static byte[] FillerBytes(string line, int length)
    {
        var pattern = Encoding.ASCII.GetBytes(line);
        var payload = new byte[length];
        for (var i = 0; i < length; i++)
        {
            payload[i] = pattern[i % pattern.Length];
        }

        return payload;
    }

    private static string FormatAddress(string? displayName, string address)
    {
        var name = StripControl(displayName);
        var addr = StripControl(address);
        return name.Length == 0 ? addr : $"{EncodePhrase(name)} <{addr}>";
    }

    private static string EncodePhrase(string value) => IsPrintableAscii(value) ? QuoteString(value) : EncodeWords(value);

    private static string EncodeHeaderText(string value)
    {
        var text = StripControl(value);
        return IsPrintableAscii(text) ? text : EncodeWords(text);
    }

    /// <summary>RFC 2047 "B" encoded words, split on character boundaries and folded onto continuation lines.</summary>
    private static string EncodeWords(string value)
    {
        var words = new List<string>();
        var chunk = new StringBuilder();
        var chunkBytes = 0;
        var position = 0;
        while (position < value.Length)
        {
            var length = char.IsHighSurrogate(value[position]) && position + 1 < value.Length ? 2 : 1;
            var bytes = Encoding.UTF8.GetByteCount(value.AsSpan(position, length));
            if (chunkBytes + bytes > EncodedWordChunkBytes && chunk.Length > 0)
            {
                words.Add(EncodedWord(chunk.ToString()));
                chunk.Clear();
                chunkBytes = 0;
            }

            chunk.Append(value, position, length);
            chunkBytes += bytes;
            position += length;
        }

        if (chunk.Length > 0)
        {
            words.Add(EncodedWord(chunk.ToString()));
        }

        return string.Join(Crlf + " ", words);
    }

    private static string EncodedWord(string text) => "=?utf-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";

    private static string QuoteString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static bool IsPrintableAscii(string value) => value.All(c => c is >= ' ' and <= '~');

    private static string StripControl(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : new string([.. value.Where(c => !char.IsControl(c))]);
}
