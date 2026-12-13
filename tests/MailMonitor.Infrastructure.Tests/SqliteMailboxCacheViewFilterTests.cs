using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>The per-account view filters of <see cref="MessageQuery"/>: read only and flagged only.</summary>
public sealed class SqliteMailboxCacheViewFilterTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero));
    private readonly AccountId _account = AccountId.New();
    private SqliteMailboxCache? _cache;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _cache?.Dispose();
        _temp.Dispose();
    }

    private async Task<SqliteMailboxCache> CreateCacheAsync()
    {
        _cache = new SqliteMailboxCache(_temp.Combine("data", "cache.db"), _time, new ListLogger<SqliteMailboxCache>());
        await _cache.InitializeAsync(Ct);
        await _cache.ApplySyncResultAsync(_account, "inbox", new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            Upserts =
            [
                Message("read", isRead: true, isFlagged: false),
                Message("read-flagged", isRead: true, isFlagged: true),
                Message("unread", isRead: false, isFlagged: null),
                Message("unread-flagged", isRead: false, isFlagged: true),
                Message("unknown", isRead: null, isFlagged: null),
            ],
            NextCursor = "c1",
        }, Ct);
        await _cache.ApplySyncResultAsync(_account, "Projects", new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            Upserts = [Message("projects-read", isRead: true, isFlagged: true, folder: "Projects")],
            NextCursor = "c1",
        }, Ct);
        return _cache;
    }

    private MessageSummary Message(string id, bool? isRead, bool? isFlagged, string folder = "INBOX") => new()
    {
        Key = new MessageKey(_account, id),
        Subject = id,
        ReceivedUtc = _time.GetUtcNow(),
        IsRead = isRead,
        IsFlagged = isFlagged,
        FolderIds = [folder],
    };

    private static async Task<string[]> IdsAsync(SqliteMailboxCache cache, MessageQuery query) =>
        [.. (await cache.QueryAsync(query with { SortBy = MessageSortField.Subject, Descending = false }, Ct)).Select(m => m.Summary.Key.ProviderMessageId)];

    [Fact]
    public async Task Read_only_excludes_unread_and_unknown_read_state()
    {
        var cache = await CreateCacheAsync();

        Assert.Equal(["projects-read", "read", "read-flagged"], await IdsAsync(cache, new MessageQuery { ReadMessagesOnly = true }));
        Assert.Equal(3, await cache.CountAsync(new MessageQuery { ReadMessagesOnly = true }, Ct));
    }

    [Fact]
    public async Task Flagged_only_excludes_unflagged_and_unknown_flag_state()
    {
        var cache = await CreateCacheAsync();

        Assert.Equal(["projects-read", "read-flagged", "unread-flagged"], await IdsAsync(cache, new MessageQuery { FlaggedOnly = true }));
    }

    [Fact]
    public async Task Filters_combine_with_each_other_and_with_the_folder_scope()
    {
        var cache = await CreateCacheAsync();

        Assert.Equal(["unread-flagged"], await IdsAsync(cache, new MessageQuery { UnreadOnly = true, FlaggedOnly = true }));
        Assert.Equal(["read-flagged"], await IdsAsync(cache, new MessageQuery { ReadMessagesOnly = true, FlaggedOnly = true, FolderId = "inbox" }));
        Assert.Equal(["projects-read"], await IdsAsync(cache, new MessageQuery { ReadMessagesOnly = true, FolderId = "Projects" }));
        Assert.Empty(await IdsAsync(cache, new MessageQuery { UnreadOnly = true, ReadMessagesOnly = true }));
    }
}
