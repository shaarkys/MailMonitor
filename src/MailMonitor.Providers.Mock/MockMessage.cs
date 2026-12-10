using MailMonitor.Core.Messages;

namespace MailMonitor.Providers.Mock;

/// <summary>Mutable in-memory state of one synthetic message. Guarded by the owning provider's lock.</summary>
internal sealed class MockMessage
{
    public required string Id { get; init; }

    /// <summary>Sequence number used for content selection (initial index or arrival slot).</summary>
    public required int Number { get; init; }

    public required int ContentSeed { get; init; }

    public required string Subject { get; init; }

    public required MailAddress From { get; init; }

    public required MailAddress To { get; init; }

    public required DateTimeOffset ReceivedUtc { get; init; }

    public required MockContentKind Kind { get; init; }

    /// <summary>Contains a tracking pixel, a deceptive link and an attachment with a hostile file name.</summary>
    public required bool IsHostile { get; init; }

    /// <summary>Attachment payload length in bytes; 0 = no attachment.</summary>
    public required int AttachmentBytes { get; init; }

    public required int BodyParagraphs { get; init; }

    public string FolderId { get; set; } = MockMailbox.InboxId;

    /// <summary>Folder the message was in before it was moved to Trash (for restore).</summary>
    public string? FolderBeforeTrash { get; set; }

    public bool IsRead { get; set; }

    public bool IsFlagged { get; set; }

    /// <summary>Exact size of the generated RFC 5322 source in bytes.</summary>
    public long SizeBytes { get; set; }

    public bool HasAttachment => AttachmentBytes > 0;
}

internal enum MockContentKind
{
    Personal = 0,
    Work = 1,
    Newsletter = 2,
    Notification = 3,
    Invoice = 4,
    Suspicious = 5,
}
