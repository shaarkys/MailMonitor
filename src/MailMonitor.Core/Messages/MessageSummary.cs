using MailMonitor.Core.Accounts;

namespace MailMonitor.Core.Messages;

/// <summary>Display name and address of a mailbox. Either part may be empty for malformed headers.</summary>
public sealed record MailAddress(string? DisplayName, string Address)
{
    /// <summary>Lower-cased domain part of the address, or empty when absent.</summary>
    public string Domain
    {
        get
        {
            var at = Address.LastIndexOf('@');
            return at >= 0 && at < Address.Length - 1
                ? Address[(at + 1)..].ToLowerInvariant()
                : string.Empty;
        }
    }

    public override string ToString() =>
        string.IsNullOrWhiteSpace(DisplayName) ? Address : $"{DisplayName} <{Address}>";
}

/// <summary>
/// Metadata of a message as retrieved from the server, without body or attachments.
/// Nullable state values mean "not known / not supported by the provider" (e.g. POP3 has no
/// server-side read flag), which the UI must render differently from "false".
/// </summary>
public sealed record MessageSummary
{
    public required MessageKey Key { get; init; }

    /// <summary>Provider folder / label identifiers containing the message.</summary>
    public IReadOnlyList<string> FolderIds { get; init; } = [];

    public string Subject { get; init; } = string.Empty;

    public MailAddress? From { get; init; }

    public IReadOnlyList<MailAddress> To { get; init; } = [];

    /// <summary>Server receive time (IMAP INTERNALDATE, Graph receivedDateTime, Gmail internalDate) in UTC.</summary>
    public DateTimeOffset ReceivedUtc { get; init; }

    /// <summary>Size in bytes, or null when the provider does not expose it.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>True when <see cref="SizeBytes"/> is an estimate (Gmail sizeEstimate, Graph PidTagMessageSize).</summary>
    public bool SizeIsApproximate { get; init; }

    public bool? IsRead { get; init; }

    public bool? IsFlagged { get; init; }

    public bool? HasAttachments { get; init; }

    /// <summary>RFC 5322 Message-ID header, informational only (never used as identity).</summary>
    public string? InternetMessageId { get; init; }

    /// <summary>Selected raw headers retrieved with the metadata (name -> values), for rules.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
}
