using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;

namespace MailMonitor.Core.Storage;

/// <summary>Local, non-authoritative annotations of a cached message.</summary>
public sealed record LocalMessageState
{
    /// <summary>Rule highlight colour (#RRGGBB).</summary>
    public string? HighlightColor { get; init; }

    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>Names of rules that matched the message in the latest evaluation.</summary>
    public IReadOnlyList<string> MatchedRules { get; init; } = [];

    /// <summary>State of the most recent remote operation on the message, if any.</summary>
    public OperationState? LastOperationState { get; init; }

    public MessageOperationKind? LastOperationKind { get; init; }

    public DateTimeOffset FirstSeenUtc { get; init; }

    /// <summary>
    /// Read state set in this application (null = no local override, the server state applies). Kept until the server
    /// reports a different read state for the message (another client read or unread it), then the server wins. Filled by
    /// the cache; <see cref="IMailboxCache.SetLocalStateAsync"/> ignores it (use <see cref="IMailboxCache.SetLocalReadAsync"/>).
    /// </summary>
    public bool? LocalRead { get; init; }

    /// <summary>
    /// The message is "new" (PopMan semantics): discovered after the scope's initial synchronization and not yet seen by
    /// the user. Filled by the cache; <see cref="IMailboxCache.SetLocalStateAsync"/> ignores it.
    /// </summary>
    public bool IsNew { get; init; }

    /// <summary>
    /// The user (or a rule) marked the message for deletion in this application; "Delete marked" later moves the marked
    /// messages to the Trash. Purely local: nothing is sent to the server when a message is marked. The mark disappears with
    /// the message (removed on the server, or no longer synchronized). Filled by the cache;
    /// <see cref="IMailboxCache.SetLocalStateAsync"/> ignores it (use <see cref="IMailboxCache.SetMarkedForDeleteAsync"/>).
    /// </summary>
    public bool MarkedForDelete { get; init; }
}

/// <summary>A cached message with its local annotations.</summary>
public sealed record CachedMessage(MessageSummary Summary, LocalMessageState Local)
{
    /// <summary>
    /// The read state shown to the user: the local override, else the server state; an unknown server state (POP3) without
    /// a local override counts as unread.
    /// </summary>
    public bool IsEffectivelyRead => Local.LocalRead ?? Summary.IsRead ?? false;
}

public enum MessageSortField
{
    ReceivedUtc = 0,
    Sender = 1,
    Subject = 2,
    Size = 3,
    Account = 4,
}

/// <summary>Query over the cache. Filtering and sorting run in SQLite with indexes.</summary>
public sealed record MessageQuery
{
    /// <summary>Restrict to these accounts; empty = all.</summary>
    public IReadOnlyList<AccountId> Accounts { get; init; } = [];

    public string? FolderId { get; init; }

    /// <summary>Case-insensitive substring over subject, sender name and sender address.</summary>
    public string? SearchText { get; init; }

    /// <summary>Only messages that are not effectively read (<see cref="CachedMessage.IsEffectivelyRead"/>).</summary>
    public bool UnreadOnly { get; init; }

    /// <summary>Only effectively read messages (<see cref="CachedMessage.IsEffectivelyRead"/>). Combined with <see cref="UnreadOnly"/> nothing matches.</summary>
    public bool ReadMessagesOnly { get; init; }

    /// <summary>Only messages flagged as new (<see cref="LocalMessageState.IsNew"/>).</summary>
    public bool NewOnly { get; init; }

    /// <summary>Only messages known to be flagged.</summary>
    public bool FlaggedOnly { get; init; }

    public MessageSortField SortBy { get; init; } = MessageSortField.ReceivedUtc;

    public bool Descending { get; init; } = true;

    public int Offset { get; init; }

    public int Limit { get; init; } = 1000;
}

/// <summary>Outcome of applying one sync step to the cache.</summary>
public sealed record SyncApplyResult(
    IReadOnlyList<MessageKey> NewlyDiscovered,
    int Updated,
    int Removed);

/// <summary>
/// Local SQLite cache of message metadata and synchronization state. The remote mailbox is always
/// authoritative; the cache can be rebuilt at any time without touching the server.
/// </summary>
public interface IMailboxCache
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<string?> GetCursorAsync(AccountId accountId, string scopeId, CancellationToken cancellationToken);

    /// <summary>
    /// Applies upserts, explicit removals, snapshot pruning (only for <see cref="SyncResultKind.CompleteSnapshot"/>)
    /// and the new cursor in one transaction. For <see cref="SyncResultKind.CursorInvalid"/> it only
    /// clears the scope's cursor. Partial results never remove messages.
    /// </summary>
    Task<SyncApplyResult> ApplySyncResultAsync(AccountId accountId, string scopeId, SyncResult result, CancellationToken cancellationToken);

    Task<IReadOnlyList<CachedMessage>> QueryAsync(MessageQuery query, CancellationToken cancellationToken);

    Task<int> CountAsync(MessageQuery query, CancellationToken cancellationToken);

    Task<CachedMessage?> GetAsync(MessageKey key, CancellationToken cancellationToken);

    Task SetLocalStateAsync(MessageKey key, LocalMessageState state, CancellationToken cancellationToken);

    /// <summary>
    /// Sets (true/false) or clears (null) the local read override of the messages (<see cref="LocalMessageState.LocalRead"/>).
    /// A message that is effectively read afterwards is no longer new. Unknown keys are ignored. Returns the number of
    /// messages updated.
    /// </summary>
    Task<int> SetLocalReadAsync(IReadOnlyList<MessageKey> keys, bool? read, CancellationToken cancellationToken);

    /// <summary>
    /// Flags messages as new (<see cref="LocalMessageState.IsNew"/>); called for messages discovered after a scope's
    /// initial synchronization. Removed and effectively read messages are not flagged. A message the account already had
    /// under another provider key (same Internet Message-ID, first seen earlier, e.g. an IMAP message moved to another
    /// monitored folder) is not flagged either, and takes over that row's local read override unless its server read state
    /// differs. Returns the number flagged.
    /// </summary>
    Task<int> MarkNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken);

    /// <summary>Clears the new flag of the messages (seen, handled by a rule or an operation). Returns the number cleared.</summary>
    Task<int> ClearNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken);

    /// <summary>Clears the new flag of every message (the user acknowledged all new mail). Returns the number cleared.</summary>
    Task<int> ClearAllNewAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sets or clears the local mark for deletion of the messages (<see cref="LocalMessageState.MarkedForDelete"/>). Only
    /// cached messages that are still present are changed; unknown or removed keys are ignored. Returns the number of
    /// messages whose mark changed.
    /// </summary>
    Task<int> SetMarkedForDeleteAsync(IReadOnlyList<MessageKey> keys, bool marked, CancellationToken cancellationToken);

    /// <summary>
    /// The keys of every present (not removed) message marked for deletion, grouped by account and newest first within an
    /// account. Its count is the number of marked messages.
    /// </summary>
    Task<IReadOnlyList<MessageKey>> GetMarkedForDeleteAsync(CancellationToken cancellationToken);

    /// <summary>Records operation state for messages (pending/confirmed/failed/ambiguous) without removing them.</summary>
    Task RecordOperationStateAsync(IReadOnlyList<MessageKey> keys, MessageOperationKind kind, OperationState state, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically marks keys as notified and returns only those not notified before. Persisted, so
    /// restarts never produce duplicate notifications.
    /// </summary>
    Task<IReadOnlyList<MessageKey>> MarkNotifiedAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken);

    Task<AccountRuntimeStatus?> GetStatusAsync(AccountId accountId, CancellationToken cancellationToken);

    Task SetStatusAsync(AccountRuntimeStatus status, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps only the listed synchronization scopes of an account: scope memberships and cursors of every other scope are
    /// deleted, and messages left without any scope are soft-removed (they disappear from queries and counts). Called when
    /// the monitored folder set is known (settings or a fresh folder listing), so folders that are no longer monitored do
    /// not leave stale messages behind. Returns the number of messages soft-removed. An empty list keeps nothing.
    /// </summary>
    Task<int> RetainScopesAsync(AccountId accountId, IReadOnlyCollection<string> scopeIds, CancellationToken cancellationToken);

    /// <summary>Removes every cached row of an account (account removal or cache rebuild).</summary>
    Task DeleteAccountDataAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>Deletes stale rows (removed messages, old notification ledger) older than the retention period.</summary>
    Task<int> CleanupAsync(TimeSpan retention, CancellationToken cancellationToken);

    Task<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken);
}

public sealed record CacheStatistics(long MessageCount, long DatabaseSizeBytes, int SchemaVersion, string SqliteVersion);
