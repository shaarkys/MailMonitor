using System.Globalization;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;

namespace MailMonitor.Providers.Mock;

/// <summary>One recorded mailbox change; versions are contiguous.</summary>
internal readonly record struct MockChange(long Version, string MessageId, string? FromFolderId, string ToFolderId);

/// <summary>
/// In-memory synthetic mailbox with a change log. Not thread-safe: <see cref="MockMailProvider"/>
/// serializes access.
/// </summary>
/// <remarks>
/// Change versions start at the creation time in Unix milliseconds. A cursor persisted by an earlier
/// provider instance (application restart, provider recreated after a settings change) therefore lies
/// below the new baseline and is reported as invalid, which triggers the controlled full
/// resynchronization a real server would require after losing its state.
/// </remarks>
internal sealed class MockMailbox
{
    public const string InboxId = "inbox";
    public const string ArchiveId = "archive";
    public const string TrashId = "trash";
    public const string JunkId = "junk";

    public const int DefaultMessageCount = 60;
    public const int LargeMessageCount = 5000;

    /// <summary>Upper bound of messages arriving during the lifetime of one instance.</summary>
    public const int MaxArrivals = 5000;

    public const int IncrementalPageSize = 200;

    public const string CursorPrefix = "mock:v";

    public static readonly TimeSpan ArrivalInterval = TimeSpan.FromMinutes(7);

    public static readonly TimeSpan InitialSpread = TimeSpan.FromDays(30);

    internal const int MaxRetainedChanges = 20_000;

    private static readonly IReadOnlyList<(string Id, string Name, FolderRole Role)> FolderDefinitions =
    [
        (InboxId, "Inbox", FolderRole.Inbox),
        (ArchiveId, "Archive", FolderRole.Archive),
        (TrashId, "Trash", FolderRole.Trash),
        (JunkId, "Junk", FolderRole.Junk),
    ];

    private readonly AccountId _accountId;
    private readonly int _seed;
    private readonly MailAddress _recipient;
    private readonly DateTimeOffset _createdUtc;
    private readonly Dictionary<string, MockMessage> _messages = new(StringComparer.Ordinal);
    private readonly List<MockChange> _changes = [];
    private readonly long _baselineVersion;
    private long _version;
    private int _arrivals;

    public MockMailbox(AccountId accountId, int seed, MailAddress recipient, int initialMessageCount, DateTimeOffset createdUtc)
    {
        _accountId = accountId;
        _seed = seed;
        _recipient = recipient;
        _createdUtc = createdUtc;
        _baselineVersion = Math.Max(1, createdUtc.ToUnixTimeMilliseconds());
        _version = _baselineVersion;

        // Anchoring the initial mailbox to the start of the UTC day keeps receive times identical for
        // every instance created on the same day.
        var anchor = new DateTimeOffset(createdUtc.UtcDateTime.Date, TimeSpan.Zero);
        var windowStart = anchor - InitialSpread;
        var slot = InitialSpread / Math.Max(1, initialMessageCount);
#pragma warning disable CA5394 // Deterministic synthetic data, not security relevant.
        var timeRandom = new Random(seed);
        for (var index = 0; index < initialMessageCount; index++)
        {
            var received = windowStart + (slot * index) + (slot * (timeRandom.NextDouble() * 0.9));
            var message = MockMessageGenerator.Create(
                MockMessageGenerator.InitialMessageId(index),
                MockMessageGenerator.MessageSeed(seed, index),
                index,
                TruncateToSeconds(received),
                recipient,
                isArrival: false);
            _messages.Add(message.Id, message);
        }
#pragma warning restore CA5394
    }

    public long Version => _version;

    public int MessageCount => _messages.Count;

    public static bool IsKnownFolder(string folderId) => FolderDefinitions.Any(f => f.Id == folderId);

    public static string FormatCursor(long version) => CursorPrefix + version.ToString(CultureInfo.InvariantCulture);

    /// <summary>Delivers every message whose arrival slot (one per <see cref="ArrivalInterval"/>) has passed.</summary>
    public void DeliverArrivals(DateTimeOffset nowUtc)
    {
        var elapsed = nowUtc - _createdUtc;
        if (elapsed < ArrivalInterval)
        {
            return;
        }

        var due = (int)Math.Min(MaxArrivals, elapsed.Ticks / ArrivalInterval.Ticks);
        while (_arrivals < due)
        {
            _arrivals++;
            var slotTime = TruncateToSeconds(_createdUtc + (ArrivalInterval * _arrivals));

            // Identity derives from the arrival time, so messages of different instances never collide
            // (the notification ledger would otherwise suppress them after a restart).
            var slotSeconds = slotTime.ToUnixTimeSeconds();
            var id = "a" + slotSeconds.ToString(CultureInfo.InvariantCulture);
            if (_messages.ContainsKey(id))
            {
                continue;
            }

            var message = MockMessageGenerator.Create(
                id,
                MockMessageGenerator.MessageSeed(_seed, slotSeconds),
                (int)(slotSeconds / 60 % 100_000),
                slotTime,
                _recipient,
                isArrival: true);
            _messages.Add(id, message);
            RecordChange(id, null, InboxId);
        }
    }

    public IReadOnlyList<MailFolder> GetFolders() =>
        [.. FolderDefinitions.Select(f =>
        {
            var inFolder = _messages.Values.Where(m => m.FolderId == f.Id).ToList();
            return new MailFolder(f.Id, f.Name, f.Role, FolderKind.Folder, UnreadCount: inFolder.Count(m => !m.IsRead), TotalCount: inFolder.Count);
        })];

    /// <summary>Parses a cursor of this instance; false for foreign, malformed, future or expired cursors.</summary>
    public bool TryParseCursor(string cursor, out long version)
    {
        version = 0;
        if (!cursor.StartsWith(CursorPrefix, StringComparison.Ordinal)
            || !long.TryParse(cursor.AsSpan(CursorPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        var oldestUsable = _changes.Count > 0 ? _changes[0].Version - 1 : _version;
        if (parsed < _baselineVersion || parsed > _version || parsed < oldestUsable)
        {
            return false;
        }

        version = parsed;
        return true;
    }

    /// <summary>Newest messages of the folder; a complete snapshot when everything fits in the limit.</summary>
    public SyncResult Snapshot(string folderId, int limit)
    {
        var inScope = _messages.Values
            .Where(m => m.FolderId == folderId)
            .OrderByDescending(m => m.ReceivedUtc)
            .ThenByDescending(m => m.Id, StringComparer.Ordinal)
            .ToList();

        var complete = inScope.Count <= limit;
        return new SyncResult
        {
            Kind = complete ? SyncResultKind.CompleteSnapshot : SyncResultKind.Partial,
            FolderId = folderId,
            Upserts = [.. inScope.Take(limit).Select(ToSummary)],
            CompleteIdSet = complete ? inScope.Select(m => m.Id).ToHashSet(StringComparer.Ordinal) : null,
            NextCursor = FormatCursor(_version),
            HasMore = false,
        };
    }

    /// <summary>Changes of the folder after <paramref name="sinceVersion"/>, one page at a time.</summary>
    public SyncResult Incremental(string folderId, long sinceVersion)
    {
        var page = new List<MockChange>();
        var hasMore = false;
        if (_changes.Count > 0)
        {
            var start = (int)Math.Max(0, sinceVersion - _changes[0].Version + 1);
            var end = Math.Min(_changes.Count, start + IncrementalPageSize);
            for (var i = start; i < end; i++)
            {
                page.Add(_changes[i]);
            }

            hasMore = end < _changes.Count;
        }

        var upserts = new List<MessageSummary>();
        var removed = new List<MessageKey>();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var touchedScope = page
            .Where(c => c.FromFolderId == folderId || c.ToFolderId == folderId)
            .Select(c => c.MessageId)
            .ToHashSet(StringComparer.Ordinal);

        // The current state is reported for every changed message, so repeated changes collapse.
        foreach (var change in page)
        {
            if (!touched.Add(change.MessageId))
            {
                continue;
            }

            var message = _messages[change.MessageId];
            if (message.FolderId == folderId)
            {
                upserts.Add(ToSummary(message));
            }
            else if (touchedScope.Contains(change.MessageId))
            {
                removed.Add(new MessageKey(_accountId, message.Id));
            }
        }

        return new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            FolderId = folderId,
            Upserts = upserts,
            Removed = removed,
            NextCursor = FormatCursor(page.Count > 0 ? page[^1].Version : sinceVersion),
            HasMore = hasMore,
        };
    }

    public MockMessage? Find(MessageKey key) =>
        key.AccountId == _accountId && key.ProviderMessageId is { } id && _messages.TryGetValue(id, out var message) ? message : null;

    /// <summary>Applies one operation to one message and records the change. Returns an error code or null.</summary>
    public string? Apply(MockMessage message, MessageOperationKind kind, string? targetFolderId)
    {
        var from = message.FolderId;
        switch (kind)
        {
            case MessageOperationKind.MarkRead:
                message.IsRead = true;
                break;
            case MessageOperationKind.MarkUnread:
                message.IsRead = false;
                break;
            case MessageOperationKind.Flag:
                message.IsFlagged = true;
                break;
            case MessageOperationKind.Unflag:
                message.IsFlagged = false;
                break;
            case MessageOperationKind.MoveToTrash:
                if (message.FolderId != TrashId)
                {
                    message.FolderBeforeTrash = message.FolderId;
                    message.FolderId = TrashId;
                }

                break;
            case MessageOperationKind.RestoreFromTrash:
                if (message.FolderId != TrashId)
                {
                    return "NotInTrash";
                }

                message.FolderId = message.FolderBeforeTrash ?? InboxId;
                message.FolderBeforeTrash = null;
                break;
            case MessageOperationKind.Archive:
                message.FolderId = ArchiveId;
                break;
            case MessageOperationKind.ReportSpam:
                message.FolderId = JunkId;
                break;
            case MessageOperationKind.MoveToFolder:
                if (targetFolderId is null || !IsKnownFolder(targetFolderId))
                {
                    return "TargetFolderNotFound";
                }

                if (targetFolderId == TrashId && message.FolderId != TrashId)
                {
                    message.FolderBeforeTrash = message.FolderId;
                }

                message.FolderId = targetFolderId;
                break;
            default:
                return "NotSupported";
        }

        RecordChange(message.Id, from, message.FolderId);
        return null;
    }

    public MessageSummary ToSummary(MockMessage message) => new()
    {
        Key = new MessageKey(_accountId, message.Id),
        FolderIds = [message.FolderId],
        Subject = message.Subject,
        From = message.From,
        To = [message.To],
        ReceivedUtc = message.ReceivedUtc,
        SizeBytes = message.SizeBytes,
        SizeIsApproximate = false,
        IsRead = message.IsRead,
        IsFlagged = message.IsFlagged,
        HasAttachments = message.HasAttachment,
        InternetMessageId = MockMimeWriter.InternetMessageId(message),
        Headers = message.Kind == MockContentKind.Newsletter
            ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["List-Unsubscribe"] = ["<https://news.example.com/unsubscribe>"],
            }
            : new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
    };

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    private void RecordChange(string messageId, string? fromFolderId, string toFolderId)
    {
        _version++;
        _changes.Add(new MockChange(_version, messageId, fromFolderId, toFolderId));
        if (_changes.Count > MaxRetainedChanges)
        {
            // Older cursors become invalid, like an expired delta token.
            _changes.RemoveRange(0, _changes.Count - MaxRetainedChanges);
        }
    }
}
