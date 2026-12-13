using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Providers;

/// <summary>Request for one synchronization step of one folder / label scope.</summary>
public sealed record SyncRequest
{
    /// <summary>Folder or label identifier; the provider's inbox when null.</summary>
    public string? FolderId { get; init; }

    /// <summary>
    /// Opaque provider cursor returned by the previous successful step (delta link, history ID,
    /// "uidvalidity:modseq", ...). Null requests an initial synchronization.
    /// </summary>
    public string? Cursor { get; init; }

    /// <summary>Maximum number of newest messages to retrieve on an initial sync (older ones load on demand).</summary>
    public int InitialMessageLimit { get; init; } = 500;
}

/// <summary>How the result relates to the server state.</summary>
public enum SyncResultKind
{
    /// <summary>Incremental changes since <see cref="SyncRequest.Cursor"/>.</summary>
    Incremental = 0,

    /// <summary>
    /// <see cref="SyncResult.CompleteIdSet"/> is the authoritative set of every message ID in scope;
    /// cached messages of the scope not in that set may be removed.
    /// </summary>
    CompleteSnapshot = 1,

    /// <summary>
    /// Partial listing (limits, paging). Absence of a message from this result must NOT be
    /// interpreted as deletion (spec section 9).
    /// </summary>
    Partial = 2,

    /// <summary>
    /// The cursor is invalid or expired (UIDVALIDITY change, delta 410, Gmail history 404). The caller
    /// must discard the scope's cursor and perform a controlled full resynchronization.
    /// </summary>
    CursorInvalid = 3,
}

/// <summary>
/// Outcome of one synchronization step. The application applies <see cref="Upserts"/>,
/// <see cref="Removed"/> and <see cref="NextCursor"/> in a single transaction, so a cursor is
/// never advanced past changes that were not applied.
/// </summary>
public sealed record SyncResult
{
    public required SyncResultKind Kind { get; init; }

    public string? FolderId { get; init; }

    public IReadOnlyList<MessageSummary> Upserts { get; init; } = [];

    /// <summary>Messages the server explicitly reported as removed from the scope.</summary>
    public IReadOnlyList<MessageKey> Removed { get; init; } = [];

    /// <summary>Only for <see cref="SyncResultKind.CompleteSnapshot"/>: every provider message ID in scope.</summary>
    public IReadOnlyCollection<string>? CompleteIdSet { get; init; }

    /// <summary>Cursor to persist with these changes; null keeps no cursor. POP3 returns an acknowledgement cursor (provider contract §4.5).</summary>
    public string? NextCursor { get; init; }

    /// <summary>True when more pages are pending; the caller repeats the request with <see cref="NextCursor"/>.</summary>
    public bool HasMore { get; init; }
}
