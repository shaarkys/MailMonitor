using System.Text;
using System.Text.RegularExpressions;
using MailMonitor.Security.Links;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MimeKit.Text;

namespace MailMonitor.Security.Content;

/// <summary>
/// Turns untrusted raw MIME into a display-safe <see cref="SafeMessageView"/> (threat model
/// T-MAIL-1..5). text/plain is preferred, otherwise HTML is
/// converted to text with MimeKit's <see cref="HtmlToText"/>. The HTML itself is only handed out rebuilt from an allowlist
/// (<see cref="SafeMessageView.Formatted"/>). Remote resources are counted but
/// never resolved or fetched, and the reader performs no network access at all. Input size,
/// MIME depth, part count, header length, HTML/text length and processing time are all bounded.
/// </summary>
public sealed partial class SafeMessageReader
{
    private const int ReadChunkSize = 81920;
    private const int MaxAnchorTextChars = 512;
    private const int MaxHtmlConverterDepth = 1024;
    private const int MaxAddressGroupDepth = 3;

    private readonly LinkInspector _linkInspector;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SafeMessageReader> _logger;

    public SafeMessageReader(LinkInspector linkInspector, TimeProvider timeProvider, ILogger<SafeMessageReader>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(linkInspector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _linkInspector = linkInspector;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<SafeMessageReader>.Instance;
    }

    /// <summary>
    /// Reads at most <see cref="SafeReadOptions.MaxInputBytes"/> from <paramref name="rawMime"/> and
    /// builds the view. Malformed input yields a view with warnings rather than an exception.
    /// </summary>
    /// <exception cref="MessageProcessingTimeoutException">Processing exceeded <see cref="SafeReadOptions.Timeout"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<SafeMessageView> ReadAsync(Stream rawMime, SafeReadOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rawMime);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        using var timeoutSource = options.Timeout == Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource()
            : new CancellationTokenSource(options.Timeout, _timeProvider);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            return await ReadCoreAsync(rawMime, options, linkedSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogTimeout(_logger, options.Timeout);
            throw new MessageProcessingTimeoutException("Processing the message took too long and was stopped.", ex);
        }
    }

    private async Task<SafeMessageView> ReadCoreAsync(Stream rawMime, SafeReadOptions options, CancellationToken cancellationToken)
    {
        var (buffer, inputTruncated) = await ReadBoundedAsync(rawMime, options.MaxInputBytes, cancellationToken).ConfigureAwait(false);
        await using (buffer.ConfigureAwait(false))
        {
            var warnings = new List<string>();
            if (inputTruncated)
            {
                warnings.Add($"The message is larger than {options.MaxInputBytes} bytes; only the beginning was processed.");
            }

            var parserOptions = new ParserOptions
            {
                MaxMimeDepth = options.MaxMimeDepth,
                MaxHeaderLength = options.MaxHeaderLength,
                MaxAddressGroupDepth = MaxAddressGroupDepth,
            };

            MimeMessage message;
            try
            {
                message = await MimeMessage.LoadAsync(parserOptions, buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (FormatException ex)
            {
                // The exception text can quote message content, so only its type is logged.
                LogMalformed(_logger, ex);
                warnings.Add("The message is malformed and could not be parsed.");
                return new SafeMessageView { Truncated = inputTruncated, Warnings = warnings };
            }

            using (message)
            {
                var builder = new ViewBuilder(this, options, warnings, cancellationToken) { Truncated = inputTruncated };
                var view = builder.Build(message);
                LogRead(_logger, view.BodySource, view.Links.Count, view.Attachments.Count, view.BlockedRemoteResources, view.Truncated, view.Warnings.Count);
                return view;
            }
        }
    }

    private static async Task<(MemoryStream Buffer, bool Truncated)> ReadBoundedAsync(Stream source, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        try
        {
            var chunk = new byte[ReadChunkSize];
            while (true)
            {
                var remaining = maxBytes + 1 - buffer.Length;
                if (remaining <= 0)
                {
                    break;
                }

                var read = await source.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }

            var truncated = buffer.Length > maxBytes;
            if (truncated)
            {
                buffer.SetLength(maxBytes);
            }

            buffer.Position = 0;
            return (buffer, truncated);
        }
        catch
        {
            await buffer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsRemoteReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return !(trimmed.StartsWith('#')
            || trimmed.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("mid:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase));
    }

    private static int CountCssRemoteReferences(string css)
    {
        try
        {
            var count = 0;
            foreach (Match match in CssUrlRegex().Matches(css))
            {
                if (IsRemoteReference(match.Groups["url"].Value))
                {
                    count++;
                }
            }

            foreach (Match match in CssImportStringRegex().Matches(css))
            {
                if (IsRemoteReference(match.Groups["url"].Value))
                {
                    count++;
                }
            }

            return count;
        }
        catch (RegexMatchTimeoutException)
        {
            // Pathological CSS: report at least one blocked reference instead of failing.
            return 1;
        }
    }

    [GeneratedRegex("""url\(\s*['"]?(?<url>[^'")\s]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex CssUrlRegex();

    [GeneratedRegex("""@import\s+['"](?<url>[^'"]*)['"]""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex CssImportStringRegex();

    [GeneratedRegex("""(?<![\w@./\-])(?:https?://|mailto:|www\.)[^\s<>"'`\u00A0]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex PlainTextUrlRegex();

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Message processing exceeded the {Timeout} budget and was stopped.")]
    private static partial void LogTimeout(ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Message could not be parsed ({ExceptionType}).")]
    private static partial void LogMalformedCore(ILogger logger, string exceptionType);

    // Exception messages can quote message content, so only the exception type is logged.
    private static void LogMalformed(ILogger logger, Exception exception)
    {
        var exceptionType = exception.GetType().Name;
        LogMalformedCore(logger, exceptionType);
    }

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Message read: body={BodySource}, links={LinkCount}, attachments={AttachmentCount}, blockedRemote={BlockedRemote}, truncated={Truncated}, warnings={WarningCount}.")]
    private static partial void LogRead(ILogger logger, BodySource bodySource, int linkCount, int attachmentCount, int blockedRemote, bool truncated, int warningCount);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "HTML conversion stopped at a limit ({ExceptionType}).")]
    private static partial void LogHtmlLimitCore(ILogger logger, string exceptionType);

    private static void LogHtmlLimit(ILogger logger, Exception exception)
    {
        var exceptionType = exception.GetType().Name;
        LogHtmlLimitCore(logger, exceptionType);
    }

    /// <summary>Per-call state for building one view.</summary>
    private sealed class ViewBuilder(SafeMessageReader owner, SafeReadOptions options, List<string> warnings, CancellationToken cancellationToken)
    {
        private readonly List<ExtractedLink> _links = [];
        private readonly HashSet<(string Href, string Display)> _linkKeys = [];
        private readonly List<AttachmentInfo> _attachments = [];
        private static readonly TimeSpan FormattingTimeout = TimeSpan.FromSeconds(3);

        private readonly Dictionary<string, MimePart> _pictures = new(StringComparer.Ordinal);
        private int _blockedRemoteResources;
        private bool _linkLimitWarned;
        private bool _attachmentLimitWarned;

        public bool Truncated { get; set; }

        public SafeMessageView Build(MimeMessage message)
        {
            var from = FormatAddresses(message.From, "sender");
            var to = FormatAddresses(message.To, "recipient");
            var cc = FormatAddresses(message.Cc, "copy recipient");
            var subject = CleanHeader(message.Subject, "subject");
            CheckSenderDisplayName(message.From);

            DateTimeOffset? date = message.Headers.Contains(HeaderId.Date) && message.Date != DateTimeOffset.MinValue
                ? message.Date.ToUniversalTime()
                : null;

            var (plainParts, htmlPart) = WalkEntities(message.Body);

            var text = string.Empty;
            var source = BodySource.None;
            string? html = null;
            if (htmlPart is not null)
            {
                html = htmlPart.Text ?? string.Empty;
                if (html.Length > options.MaxHtmlChars)
                {
                    html = html[..options.MaxHtmlChars];
                    Truncated = true;
                    warnings.Add("The HTML content is very large; only the beginning was examined.");
                }
            }

            if (plainParts.Count > 0)
            {
                var combined = plainParts.Count == 1
                    ? plainParts[0].Text ?? string.Empty
                    : string.Join("\n\n", plainParts.Select(p => p.Text ?? string.Empty));
                text = CleanBody(combined);
                source = BodySource.PlainTextPart;
            }
            else if (html is not null)
            {
                text = CleanBody(ConvertHtml(html));
                source = BodySource.ConvertedFromHtml;
            }

            if (html is not null)
            {
                ScanHtml(html);
            }

            ExtractPlainTextLinks(text);

            return new SafeMessageView
            {
                From = from,
                To = to,
                Cc = cc,
                Subject = subject,
                DateUtc = date,
                PlainText = text,
                Formatted = html is null ? null : Format(html),
                HasHtml = html is not null,
                BodySource = source,
                Truncated = Truncated,
                Links = _links,
                BlockedRemoteResources = _blockedRemoteResources,
                Attachments = _attachments,
                Warnings = warnings,
            };
        }

        private (List<TextPart> PlainParts, TextPart? Html) WalkEntities(MimeEntity? root)
        {
            var plainParts = new List<TextPart>();
            TextPart? htmlPart = null;
            if (root is null)
            {
                return (plainParts, htmlPart);
            }

            var depthWarned = false;
            var partsSeen = 0;
            var stack = new Stack<MimeEntity>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++partsSeen > options.MaxParts)
                {
                    warnings.Add($"The message has more than {options.MaxParts} parts; the remaining parts were ignored.");
                    Truncated = true;
                    break;
                }

                var entity = stack.Pop();
                switch (entity)
                {
                    case Multipart multipart:
                        for (var i = multipart.Count - 1; i >= 0; i--)
                        {
                            stack.Push(multipart[i]);
                        }

                        break;

                    case MessagePart messagePart:
                        AddAttachment(
                            new AttachmentInfo
                        {
                            SanitizedFileName = messagePart.ContentDisposition?.FileName is { } attachedName
                                ? AttachmentFileNameSanitizer.Sanitize(attachedName)
                                : AttachmentFileNameSanitizer.SuggestEmlFileName(messagePart.Message?.Subject),
                            OriginalFileNameForDisplay = DisplayTextSanitizer.EscapeInvisible(messagePart.ContentDisposition?.FileName ?? string.Empty, 255),
                            ContentType = DisplayTextSanitizer.CleanSingleLine(messagePart.ContentType.MimeType, 255),
                            ApproximateSizeBytes = null,
                            IsPotentiallyDangerous = false,
                            IsInline = false,
                        },
                            messagePart.ContentDisposition?.FileName);
                        break;

                    case MimePart part when part.ContentType.MediaType.Equals("multipart", StringComparison.OrdinalIgnoreCase):
                        // MimeKit turns multiparts nested deeper than MaxMimeDepth into opaque leaves.
                        if (!depthWarned)
                        {
                            warnings.Add($"The message is nested more than {options.MaxMimeDepth} levels deep; deeper parts were not examined.");
                            depthWarned = true;
                        }

                        break;

                    case TextPart textPart when !textPart.IsAttachment && textPart.IsPlain:
                        plainParts.Add(textPart);
                        break;

                    case TextPart textPart when !textPart.IsAttachment && textPart.IsHtml && htmlPart is null:
                        htmlPart = textPart;
                        break;

                    case MimePart part:
                        if (part.ContentId is { Length: > 0 } contentId)
                        {
                            _pictures.TryAdd(contentId, part);
                        }

                        AddAttachment(DescribeAttachment(part), part.FileName);
                        break;
                }
            }

            return (plainParts, htmlPart);
        }

        private static AttachmentInfo DescribeAttachment(MimePart part)
        {
            var original = part.FileName;
            var sanitized = AttachmentFileNameSanitizer.Sanitize(original);
            var disposition = part.ContentDisposition?.Disposition;
            var isInline = disposition is not null
                ? disposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase)
                : part.ContentId is not null;

            return new AttachmentInfo
            {
                SanitizedFileName = sanitized,
                OriginalFileNameForDisplay = DisplayTextSanitizer.EscapeInvisible(original ?? string.Empty, 255),
                ContentType = DisplayTextSanitizer.CleanSingleLine(part.ContentType.MimeType, 255),
                ApproximateSizeBytes = EstimateDecodedSize(part),
                IsPotentiallyDangerous = AttachmentRiskClassifier.IsPotentiallyDangerous(sanitized, original),
                IsInline = isInline,
            };
        }

        private static long? EstimateDecodedSize(MimePart part)
        {
            var stream = part.Content?.Stream;
            if (stream is null || !stream.CanSeek)
            {
                return null;
            }

            var encodedLength = stream.Length;
            return part.ContentTransferEncoding switch
            {
                ContentEncoding.Base64 => encodedLength * 3 / 4,
                _ => encodedLength,
            };
        }

        /// <summary>The formatted page is optional: a message built to make it slow must not cost the text as well.</summary>
        private FormattedMessage? Format(string html)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(FormattingTimeout);
            try
            {
                return new HtmlMessageSanitizer(owner._linkInspector, options.MaxLinks, budget.Token).Sanitize(html, _pictures);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private void AddAttachment(AttachmentInfo attachment, string? originalName)
        {
            if (_attachments.Count >= options.MaxAttachments)
            {
                if (!_attachmentLimitWarned)
                {
                    warnings.Add($"The message has more than {options.MaxAttachments} attachments; only the first are listed.");
                    _attachmentLimitWarned = true;
                }

                Truncated = true;
                return;
            }

            if (DisplayTextSanitizer.ContainsBidiOrInvisible(originalName))
            {
                AddWarningOnce("An attachment name contains invisible or text-direction control characters.");
            }

            _attachments.Add(attachment);
        }

        private string ConvertHtml(string html)
        {
            var converter = new HtmlToText
            {
                OutputLinkUrls = false,
                OutputImageAltText = true,
                MaxInputLength = options.MaxHtmlChars,
                MaxOutputLength = options.MaxTextChars + 1,
                MaxElementDepth = MaxHtmlConverterDepth,
            };

            using var reader = new StringReader(html);
            using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                converter.Convert(reader, writer);
            }
            catch (FormatException ex)
            {
                // A conversion limit was hit; the writer holds the partial output.
                LogHtmlLimit(owner._logger, ex);
                Truncated = true;
                warnings.Add(writer.GetStringBuilder().Length >= options.MaxTextChars
                    ? "The message text is very long; only the beginning is shown."
                    : "The HTML content is too complex; only part of the text is shown.");
            }

            return writer.ToString();
        }

        /// <summary>
        /// Leaves at most one empty line in a row and none at the start: newsletters turn their layout into dozens of lines that hold
        /// nothing or only invisible characters.
        /// </summary>
        private static string CollapseEmptyLines(string text)
        {
            var result = new StringBuilder(text.Length);
            var pendingEmptyLine = false;
            foreach (var line in text.AsSpan().EnumerateLines())
            {
                if (IsEmptyLine(line))
                {
                    pendingEmptyLine = true;
                    continue;
                }

                if (result.Length > 0)
                {
                    result.Append(pendingEmptyLine ? "\n\n" : "\n");
                }

                pendingEmptyLine = false;
                result.Append(line);
            }

            return result.ToString();
        }

        private static bool IsEmptyLine(ReadOnlySpan<char> line)
        {
            foreach (var c in line)
            {
                if (!char.IsWhiteSpace(c) && c != '\u034F'
                    && char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Control))
                {
                    return false;
                }
            }

            return true;
        }

        private string CleanBody(string text)
        {
            var cleaned = DisplayTextSanitizer.CleanMultiline(CollapseEmptyLines(text), options.MaxTextChars, out var truncated);
            if (truncated && !Truncated)
            {
                warnings.Add("The message text is very long; only the beginning is shown.");
            }

            Truncated |= truncated;
            if (DisplayTextSanitizer.ContainsBidiOrInvisible(text))
            {
                AddWarningOnce("Invisible or text-direction control characters were removed from the message text.");
            }

            return cleaned;
        }

        private string CleanHeader(string? value, string fieldDescription)
        {
            if (DisplayTextSanitizer.ContainsBidiOrInvisible(value))
            {
                warnings.Add($"Invisible or text-direction control characters were removed from the {fieldDescription}.");
            }

            return DisplayTextSanitizer.CleanSingleLine(value, options.MaxHeaderDisplayChars);
        }

        private string FormatAddresses(InternetAddressList list, string fieldDescription)
        {
            var builder = new StringBuilder();
            AppendAddresses(builder, list, 0);
            return CleanHeader(builder.ToString(), fieldDescription);
        }

        private void AppendAddresses(StringBuilder builder, IEnumerable<InternetAddress> addresses, int depth)
        {
            foreach (var address in addresses)
            {
                if (builder.Length > options.MaxHeaderDisplayChars)
                {
                    return;
                }

                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(", ");
                }

                switch (address)
                {
                    case MailboxAddress mailbox:
                        var name = mailbox.Name;
                        if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, mailbox.Address, StringComparison.OrdinalIgnoreCase))
                        {
                            builder.Append(name).Append(" <").Append(mailbox.Address).Append('>');
                        }
                        else
                        {
                            builder.Append(mailbox.Address);
                        }

                        break;

                    case GroupAddress group when depth < MaxAddressGroupDepth:
                        builder.Append(group.Name).Append(": ");
                        AppendAddresses(builder, group.Members, depth + 1);
                        builder.Append(';');
                        break;

                    default:
                        builder.Append(address.Name);
                        break;
                }
            }
        }

        private void CheckSenderDisplayName(InternetAddressList from)
        {
            foreach (var mailbox in from.Mailboxes)
            {
                var name = mailbox.Name;
                if (!string.IsNullOrEmpty(name)
                    && name.Contains('@', StringComparison.Ordinal)
                    && !name.Contains(mailbox.Address, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add("The sender's display name contains an e-mail address that differs from the actual sender address.");
                    return;
                }
            }
        }

        private void ScanHtml(string html)
        {
            using var reader = new StringReader(html);
            var tokenizer = new HtmlTokenizer(reader);
            string? anchorHref = null;
            var anchorText = new StringBuilder();
            var inStyle = false;
            var tokenCount = 0;

            try
            {
                while (tokenizer.ReadNextToken(out var token))
                {
                    if ((++tokenCount & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    switch (token)
                    {
                        case HtmlTagToken tag:
                            var name = tag.Name;
                            if (tag.IsEndTag)
                            {
                                if (IsTag(name, "a"))
                                {
                                    FinishAnchor(ref anchorHref, anchorText);
                                }
                                else if (IsTag(name, "style"))
                                {
                                    inStyle = false;
                                }

                                break;
                            }

                            if (IsTag(name, "a"))
                            {
                                FinishAnchor(ref anchorHref, anchorText);
                                anchorHref = GetAttribute(tag, "href");
                                if (tag.IsEmptyElement)
                                {
                                    FinishAnchor(ref anchorHref, anchorText);
                                }
                            }
                            else if (IsTag(name, "area") && GetAttribute(tag, "href") is { } areaHref)
                            {
                                AddLink(areaHref, GetAttribute(tag, "alt") ?? string.Empty, LinkOrigin.HtmlAnchor);
                            }
                            else if (IsTag(name, "style") && !tag.IsEmptyElement)
                            {
                                inStyle = true;
                            }

                            CountTagResources(tag);
                            break;

                        case HtmlDataToken data when inStyle:
                            _blockedRemoteResources += CountCssRemoteReferences(data.Data);
                            break;

                        case HtmlDataToken data when anchorHref is not null && anchorText.Length < MaxAnchorTextChars:
                            anchorText.Append(data.Data, 0, Math.Min(data.Data.Length, MaxAnchorTextChars - anchorText.Length));
                            break;
                    }
                }
            }
            catch (FormatException ex)
            {
                LogHtmlLimit(owner._logger, ex);
                warnings.Add("The HTML content is too complex; not all links and remote resources could be examined.");
            }

            FinishAnchor(ref anchorHref, anchorText);
        }

        private void FinishAnchor(ref string? href, StringBuilder text)
        {
            if (href is not null)
            {
                AddLink(href, text.ToString(), LinkOrigin.HtmlAnchor);
            }

            href = null;
            text.Clear();
        }

        private void CountTagResources(HtmlTagToken tag)
        {
            var name = tag.Name;
            var isObject = IsTag(name, "object");
            var hrefIsResource = IsTag(name, "link") || IsTag(name, "image") || IsTag(name, "use") || IsTag(name, "feimage");
            var isMeta = IsTag(name, "meta");
            foreach (var attribute in tag.Attributes)
            {
                var attributeName = attribute.Name;
                var value = attribute.Value;
                if (IsTag(attributeName, "src") || IsTag(attributeName, "lowsrc") || IsTag(attributeName, "dynsrc")
                    || IsTag(attributeName, "poster") || IsTag(attributeName, "background") || IsTag(attributeName, "codebase")
                    || (isObject && IsTag(attributeName, "data"))
                    || (hrefIsResource && (IsTag(attributeName, "href") || IsTag(attributeName, "xlink:href"))))
                {
                    if (IsRemoteReference(value))
                    {
                        _blockedRemoteResources++;
                    }
                }
                else if (IsTag(attributeName, "srcset") || IsTag(attributeName, "imagesrcset"))
                {
                    if (!string.IsNullOrWhiteSpace(value)
                        && value.Split(',').Any(candidate => IsRemoteReference(candidate.Trim().Split(' ')[0])))
                    {
                        _blockedRemoteResources++;
                    }
                }
                else if (IsTag(attributeName, "style") && value is not null)
                {
                    _blockedRemoteResources += CountCssRemoteReferences(value);
                }
                else if (isMeta && IsTag(attributeName, "content") && value is not null
                    && value.Contains("url=", StringComparison.OrdinalIgnoreCase)
                    && tag.Attributes.Any(a => IsTag(a.Name, "http-equiv") && IsTag(a.Value ?? string.Empty, "refresh")))
                {
                    _blockedRemoteResources++;
                }
            }
        }

        private void ExtractPlainTextLinks(string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            MatchCollection matches;
            try
            {
                matches = PlainTextUrlRegex().Matches(text);
                _ = matches.Count; // evaluate inside the try so a timeout is handled here
            }
            catch (RegexMatchTimeoutException)
            {
                warnings.Add("Not all links in the message text could be examined.");
                return;
            }

            foreach (Match match in matches)
            {
                var value = TrimTrailingPunctuation(match.Value);
                if (value.Length == 0)
                {
                    continue;
                }

                var href = value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "http://" + value : value;
                AddLink(href, value, LinkOrigin.PlainText);
            }
        }

        private static string TrimTrailingPunctuation(string value)
        {
            var end = value.Length;
            while (end > 0)
            {
                var c = value[end - 1];
                if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or ']' or '}' or '>')
                {
                    end--;
                }
                else if (c == ')' && value.AsSpan(0, end).Count('(') < value.AsSpan(0, end).Count(')'))
                {
                    end--;
                }
                else
                {
                    break;
                }
            }

            return value[..end];
        }

        private void AddLink(string href, string displayText, LinkOrigin origin)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_links.Count >= options.MaxLinks)
            {
                if (!_linkLimitWarned)
                {
                    warnings.Add($"The message contains more than {options.MaxLinks} links; only the first are listed.");
                    _linkLimitWarned = true;
                }

                return;
            }

            var display = DisplayTextSanitizer.CleanSingleLine(displayText, MaxAnchorTextChars);
            var rawHref = href.Trim();
            if (!_linkKeys.Add((rawHref, display)))
            {
                return;
            }

            var inspection = owner._linkInspector.Inspect(rawHref, displayText);
            _links.Add(new ExtractedLink(DisplayTextSanitizer.EscapeInvisible(rawHref, LinkInspector.MaxUrlLength), display, origin, inspection));
        }

        private void AddWarningOnce(string warning)
        {
            if (!warnings.Contains(warning))
            {
                warnings.Add(warning);
            }
        }

        private static string? GetAttribute(HtmlTagToken tag, string attributeName)
        {
            foreach (var attribute in tag.Attributes)
            {
                if (IsTag(attribute.Name, attributeName))
                {
                    return attribute.Value;
                }
            }

            return null;
        }

        private static bool IsTag(string name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
    }
}
