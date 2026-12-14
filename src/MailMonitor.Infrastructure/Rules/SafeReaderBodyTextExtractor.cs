using MailMonitor.Core.Rules;
using MailMonitor.Security.Content;

namespace MailMonitor.Infrastructure.Rules;

/// <summary>
/// <see cref="IMessageBodyTextExtractor"/> on top of the safe preview reader: MIME parsing by MimeKit with the reader's
/// depth/part/time limits, HTML converted to text without executing or loading anything. Links and attachments are
/// ignored for rules.
/// </summary>
public sealed class SafeReaderBodyTextExtractor : IMessageBodyTextExtractor
{
    private readonly SafeMessageReader _reader;

    public SafeReaderBodyTextExtractor(SafeMessageReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _reader = reader;
    }

    public async Task<string?> ExtractPlainTextAsync(Stream rawMessage, int maxChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rawMessage);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);

        var options = new SafeReadOptions
        {
            MaxInputBytes = rawMessage.CanSeek ? Math.Max(1, rawMessage.Length - rawMessage.Position) : SafeReadOptions.Default.MaxInputBytes,
            MaxTextChars = maxChars,
            MaxLinks = 0,
            MaxAttachments = 0,
            Timeout = TimeSpan.FromSeconds(5),
        };

        try
        {
            var view = await _reader.ReadAsync(rawMessage, options, cancellationToken).ConfigureAwait(false);
            if (view.BodySource == BodySource.None)
            {
                return string.Empty;
            }

            var text = view.PlainText ?? string.Empty;
            return text.Length <= maxChars ? text : text[..maxChars];
        }
        catch (MessageProcessingTimeoutException)
        {
            // Pathological content: the body is treated as unavailable (body conditions do not match).
            return null;
        }
    }
}
