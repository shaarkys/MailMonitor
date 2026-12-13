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
}

/// <summary>A cached message with its local annotations.</summary>
public sealed record CachedMessage(MessageSummary Summary, LocalMessageState Local);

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

    public bool UnreadOnly { get; init; }

    /// <summary>Only messages known to be read (an unknown read state is excluded). Combined with <see cref="UnreadOnly"/> nothing matches.</summary>
    public bool ReadMessagesOnly { get; init; }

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
