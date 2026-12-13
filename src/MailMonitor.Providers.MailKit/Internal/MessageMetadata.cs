using System.Globalization;
using MailMonitor.Core.Messages;
using MailMonitor.Security.Text;
using MimeKit;
using MimeKit.Utils;

namespace MailMonitor.Providers.MailKit.Internal;

/// <summary>
/// Conversion of untrusted header data into <see cref="MessageSummary"/> values (imap-pop3.md §7,
/// threat model T-MAIL-3). Display fields are stripped of control and bidi/invisible characters and
/// length-limited; parsing uses explicit <see cref="ParserOptions"/> limits instead of the mutable
/// global default.
/// </summary>
internal static class MessageMetadata
{
    internal const int MaxSubjectLength = 1000;
    internal const int MaxNameLength = 256;
    internal const int MaxAddressLength = 320;
    internal const int MaxHeaderValueLength = 2000;
    internal const int MaxValuesPerHeader = 20;
    internal const int MaxRecipients = 100;

    /// <summary>Parser limits from imap-pop3.md §7. A new instance per call so nobody can mutate a shared one.</summary>
    public static ParserOptions CreateParserOptions()
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 64;
        options.MaxHeaderLength = 64 * 1024;
        options.MaxAddressGroupDepth = 3;
        options.AddressParserComplianceMode = RfcComplianceMode.Loose;
        options.ParameterComplianceMode = RfcComplianceMode.Loose;
        options.Rfc2047ComplianceMode = RfcComplianceMode.Loose;
        return options;
    }

    public static string CleanSubject(string? subject) => DisplayTextSanitizer.CleanSingleLine(subject, MaxSubjectLength);

    public static MailAddress? ToMailAddress(InternetAddressList? list) =>
        list?.Mailboxes.Select(ToMailAddress).FirstOrDefault();

    public static IReadOnlyList<MailAddress> ToMailAddresses(InternetAddressList? list) =>
        list is null ? [] : [.. list.Mailboxes.Take(MaxRecipients).Select(ToMailAddress)];

    public static MailAddress ToMailAddress(MailboxAddress mailbox)
    {
        var name = DisplayTextSanitizer.CleanSingleLine(mailbox.Name, MaxNameLength);
        var address = DisplayTextSanitizer.CleanSingleLine(mailbox.Address, MaxAddressLength);
        return new MailAddress(string.IsNullOrEmpty(name) ? null : name, address);
    }

    /// <summary>Selected header fields (name -> values, case-insensitive) for rules, sanitized and bounded.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> SelectHeaders(HeaderList? headers, IEnumerable<string> names)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
        {
            return result;
        }

        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var collected = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if (!wanted.Contains(header.Field))
            {
                continue;
            }

            if (!collected.TryGetValue(header.Field, out var values))
            {
                values = [];
                collected[header.Field] = values;
            }

            if (values.Count < MaxValuesPerHeader)
            {
                values.Add(DisplayTextSanitizer.CleanSingleLine(header.Value, MaxHeaderValueLength));
            }
        }

        foreach (var (name, values) in collected)
        {
            result[name] = values;
        }

        return result;
    }

    /// <summary>Message-ID header without angle brackets, sanitized; informational only.</summary>
    public static string? CleanMessageId(string? messageId)
    {
        var cleaned = DisplayTextSanitizer.CleanSingleLine(messageId, 998);
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>
    /// Receive time for POP3 messages (no INTERNALDATE): the timestamp of the topmost <c>Received</c> header,
    /// which the receiving server wrote, else the <c>Date</c> header, else <paramref name="fallback"/>.
    /// </summary>
    public static DateTimeOffset ReceivedTime(HeaderList headers, DateTimeOffset fallback)
    {
        var received = headers.FirstOrDefault(h => h.Id == HeaderId.Received)?.Value;
        if (received is not null)
        {
            var semicolon = received.LastIndexOf(';');
            if (semicolon >= 0 && DateUtils.TryParse(received[(semicolon + 1)..].Trim(), out var receivedAt))
            {
                return receivedAt.ToUniversalTime();
            }
        }

        var date = headers[HeaderId.Date];
        if (date is not null && DateUtils.TryParse(date, out var sent))
        {
            return sent.ToUniversalTime();
        }

        return fallback.ToUniversalTime();
    }

    /// <summary>True when any part of a parsed MIME header block declares an attachment (top level only).</summary>
    public static bool? HasAttachmentFromHeaders(HeaderList headers)
    {
        var contentType = headers[HeaderId.ContentType];
        if (contentType is null)
        {
            return false;
        }

        // Only the top-level Content-Type is known without the body: a multipart/mixed message usually carries
        // attachments, but this is a guess, so the value is reported as unknown.
        return contentType.TrimStart().StartsWith("multipart/mixed", true, CultureInfo.InvariantCulture) ? null : false;
    }
}
