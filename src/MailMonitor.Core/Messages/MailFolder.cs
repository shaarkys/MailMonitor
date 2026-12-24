namespace MailMonitor.Core.Messages;

/// <summary>Well-known role of a folder or label.</summary>
public enum FolderRole
{
    None = 0,
    Inbox = 1,
    Trash = 2,
    Archive = 3,
    Junk = 4,
    Sent = 5,
    Drafts = 6,
    All = 7,
}

/// <summary>Whether a container is a traditional folder (one location per message) or a label (many).</summary>
public enum FolderKind
{
    Folder = 0,
    Label = 1,
}

/// <summary>A folder (IMAP/Graph) or label (Gmail). POP3 exposes a single implicit inbox.</summary>
/// <param name="NameRole">
/// The role the name suggests while another folder of the mailbox holds that role (for example a "Trash" created by another
/// mail program next to the server's own "Deleted Items"); otherwise <see cref="FolderRole.None"/>. Only for deciding what is
/// monitored: messages are never moved to such a folder.
/// </param>
public sealed record MailFolder(
    string Id,
    string DisplayName,
    FolderRole Role,
    FolderKind Kind,
    string? ParentId = null,
    int? UnreadCount = null,
    int? TotalCount = null,
    FolderRole NameRole = FolderRole.None);
