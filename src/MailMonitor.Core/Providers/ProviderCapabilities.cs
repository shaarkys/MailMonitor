namespace MailMonitor.Core.Providers;

/// <summary>
/// Explicit description of what a provider (for a specific account/server) can do. The UI hides or
/// disables unsupported actions; the application rejects them. Unsupported functionality is never
/// emulated in a way that could mislead the user or lose data (spec section 6).
/// </summary>
[Flags]
public enum ProviderCapabilities : long
{
    None = 0,

    /// <summary>Multiple folders exist and can be listed.</summary>
    Folders = 1L << 0,

    /// <summary>Containers are labels; a message can be in several at once (Gmail).</summary>
    Labels = 1L << 1,

    /// <summary>Server keeps a read/unread state (not POP3).</summary>
    ServerReadState = 1L << 2,

    MarkReadUnread = 1L << 3,
    FlagUnflag = 1L << 4,

    /// <summary>Recoverable deletion into a Trash/Deleted Items container.</summary>
    MoveToTrash = 1L << 5,

    RestoreFromTrash = 1L << 6,
    Archive = 1L << 7,
    ReportSpam = 1L << 8,
    MoveToFolder = 1L << 9,

    /// <summary>Irreversible deletion (POP3 DELE+QUIT, IMAP UID EXPUNGE, Graph permanentDelete). Never default.</summary>
    PermanentDelete = 1L << 10,

    /// <summary>Headers/metadata can be retrieved without downloading the full message (IMAP, POP3 TOP, APIs).</summary>
    HeadersOnlyRetrieval = 1L << 11,

    /// <summary>Server supplies incremental changes (Graph delta, Gmail history, IMAP CONDSTORE/QRESYNC).</summary>
    IncrementalSync = 1L << 12,

    /// <summary>Server can push change notifications to an open connection (IMAP IDLE).</summary>
    PushNotifications = 1L << 13,

    /// <summary>Full RFC 5322 source can be downloaded on demand.</summary>
    RawMime = 1L << 14,

    /// <summary>Exact message size in bytes is available.</summary>
    ExactSize = 1L << 15,

    /// <summary>Server reports deleted messages explicitly (delta @removed, history, QRESYNC VANISHED).</summary>
    ReportsDeletions = 1L << 16,
}
