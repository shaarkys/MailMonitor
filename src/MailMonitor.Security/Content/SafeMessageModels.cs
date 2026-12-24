using MailMonitor.Security.Links;

namespace MailMonitor.Security.Content;

/// <summary>Limits applied by <see cref="SafeMessageReader"/>. Defaults follow threat model T-MAIL-4.</summary>
public sealed record SafeReadOptions
{
    public static SafeReadOptions Default { get; } = new();

    /// <summary>Bytes read from the input; the rest is ignored and the view is flagged truncated.</summary>
    public long MaxInputBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>Maximum characters of body text in the view.</summary>
    public int MaxTextChars { get; init; } = 200_000;

    /// <summary>Maximum characters of HTML fed to the converter and link scanner.</summary>
    public int MaxHtmlChars { get; init; } = 4 * 1024 * 1024;

    /// <summary>MIME nesting depth; deeper parts are treated as opaque leaves by MimeKit.</summary>
    public int MaxMimeDepth { get; init; } = 32;

    /// <summary>Maximum MIME entities examined.</summary>
    public int MaxParts { get; init; } = 1000;

    /// <summary>Maximum size in bytes of a single raw header; larger headers make the message malformed.</summary>
    public int MaxHeaderLength { get; init; } = 64 * 1024;

    /// <summary>Maximum links reported.</summary>
    public int MaxLinks { get; init; } = 500;

    /// <summary>Maximum attachments reported.</summary>
    public int MaxAttachments { get; init; } = 200;

    /// <summary>Maximum characters of each displayed header field (subject, address lists).</summary>
    public int MaxHeaderDisplayChars { get; init; } = 2000;

    /// <summary>Overall processing budget.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxInputBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTextChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxHtmlChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxMimeDepth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxParts);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxHeaderLength);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxLinks);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxAttachments);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxHeaderDisplayChars);
        if (Timeout <= TimeSpan.Zero && Timeout != System.Threading.Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Timeout must be positive or infinite.");
        }
    }
}

/// <summary>Where <see cref="SafeMessageView.PlainText"/> came from.</summary>
public enum BodySource
{
    None = 0,
    PlainTextPart = 1,
    ConvertedFromHtml = 2,
}

/// <summary>Where a link was found.</summary>
public enum LinkOrigin
{
    HtmlAnchor = 0,
    PlainText = 1,
}

/// <summary>A link found in a message, with its sanitized display text and safety assessment.</summary>
public sealed record ExtractedLink(string Href, string DisplayText, LinkOrigin Origin, LinkInspection Inspection);

/// <summary>Metadata of an attachment. Content is never opened or executed.</summary>
public sealed record AttachmentInfo
{
    /// <summary>Safe file-name component produced by <see cref="AttachmentFileNameSanitizer"/>.</summary>
    public required string SanitizedFileName { get; init; }

    /// <summary>The name the sender supplied, with invisible/bidi characters escaped visibly (e.g. "\u202E").</summary>
    public required string OriginalFileNameForDisplay { get; init; }

    public required string ContentType { get; init; }

    /// <summary>Approximate decoded size in bytes; null when unknown.</summary>
    public long? ApproximateSizeBytes { get; init; }

    public bool IsPotentiallyDangerous { get; init; }

    /// <summary>True when the part is marked inline (e.g. an embedded image) rather than as an attachment.</summary>
    public bool IsInline { get; init; }
}

/// <summary>Display-safe projection of an untrusted message. All strings are sanitized for display.</summary>
public sealed record SafeMessageView
{
    public string From { get; init; } = string.Empty;

    public string To { get; init; } = string.Empty;

    public string Cc { get; init; } = string.Empty;

    public string Subject { get; init; } = string.Empty;

    public DateTimeOffset? DateUtc { get; init; }

    public string PlainText { get; init; } = string.Empty;

    /// <summary>The rebuilt HTML body for the isolated formatted view; null when there is none or it is too large or complex.</summary>
    public FormattedMessage? Formatted { get; init; }

    /// <summary>The message has an HTML body.</summary>
    public bool HasHtml { get; init; }

    public BodySource BodySource { get; init; }

    /// <summary>True when the input, the HTML or the text was cut at a configured limit.</summary>
    public bool Truncated { get; init; }

    public IReadOnlyList<ExtractedLink> Links { get; init; } = [];

    /// <summary>Remote resources (images, stylesheets, frames, ...) referenced by HTML. None are ever fetched.</summary>
    public int BlockedRemoteResources { get; init; }

    public IReadOnlyList<AttachmentInfo> Attachments { get; init; } = [];

    /// <summary>User-presentable notes about limits hit or problems found. Never contain message content.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Raised when processing exceeded <see cref="SafeReadOptions.Timeout"/>.</summary>
public sealed class MessageProcessingTimeoutException : TimeoutException
{
    public MessageProcessingTimeoutException()
        : base("Processing the message took too long and was stopped.")
    {
    }

    public MessageProcessingTimeoutException(string message)
        : base(message)
    {
    }

    public MessageProcessingTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
