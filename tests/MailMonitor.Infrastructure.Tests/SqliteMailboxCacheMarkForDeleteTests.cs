using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>Local marks for deletion in the SQLite cache (schema v4).</summary>
public sealed class SqliteMailboxCacheMarkForDeleteTests : IDisposable
{
    private const string Inbox = "INBOX";

    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero));
    private readonly List<SqliteMailboxCache> _caches = [];
    private readonly AccountId _account = AccountId.New();
    private readonly AccountId _other = AccountId.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string DatabasePath => _temp.Combine("data", "cache.db");

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        _temp.Dispose();
    }

    private async Task<SqliteMailboxCache> CreateCacheAsync()
    {
        var cache = new SqliteMailboxCache(DatabasePath, _time, NullLogger<SqliteMailboxCache>.Instance);
        _caches.Add(cache);
        await cache.InitializeAsync(Ct);
        return cache;
    }

    private MessageSummary Message(AccountId account, string id, int minutesAgo = 0) => new()
    {
        Key = new MessageKey(account, id),
        Subject = "Subject " + id,
        ReceivedUtc = _time.GetUtcNow().AddMinutes(-minutesAgo),
        IsRead = false,
        FolderIds = [Inbox],
    };

    private static async Task UpsertAsync(SqliteMailboxCache cache, AccountId account, params MessageSummary[] messages) =>
        await cache.ApplySyncResultAsync(
            account,
            Inbox,
            new SyncResult { Kind = SyncResultKind.Incremental, Upserts = messages, NextCursor = "c1" },
            Ct);

    [Fact]
    public async Task Version3_database_is_migrated_with_nothing_marked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            var statements = new List<string> { CacheSchema.CreateVersionTable };
            statements.AddRange(CacheSchema.Migrations.Where(m => m.Version <= 3).SelectMany(m => m.Statements));
            statements.Add("INSERT INTO schema_version (id, version) VALUES (1, 3);");
            statements.Add(
                "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, is_read) " +
                $"VALUES ('{_account}', 'old', 'Old message', 1, 1, 1, 0);");
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(Ct);
            }
        }

        var cache = await CreateCacheAsync();

        Assert.Equal(4, CacheSchema.CurrentVersion);
        Assert.Equal(CacheSchema.CurrentVersion, (await cache.GetStatisticsAsync(Ct)).SchemaVersion);
        var key = new MessageKey(_account, "old");
        Assert.False((await cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        Assert.Empty(await cache.GetMarkedForDeleteAsync(Ct));

        // The new column works on the migrated database.
        Assert.Equal(1, await cache.SetMarkedForDeleteAsync([key], marked: true, Ct));
        Assert.True((await cache.GetAsync(key, Ct))!.Local.MarkedForDelete);
        Assert.Equal([key], await cache.GetMarkedForDeleteAsync(Ct));
    }

    [Fact]
    public async Task Marks_are_set_cleared_counted_and_survive_a_reopen()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, _account, Message(_account, "a", 2), Message(_account, "b", 1), Message(_account, "c", 0));
        await UpsertAsync(cache, _other, Message(_other, "x"));
        var a = new MessageKey(_account, "a");
        var b = new MessageKey(_account, "b");
        var c = new MessageKey(_account, "c");
        var x = new MessageKey(_other, "x");

        Assert.Equal(4, await cache.SetMarkedForDeleteAsync([a, b, x, c], marked: true, Ct));
        // Already marked messages are not counted again.
        Assert.Equal(0, await cache.SetMarkedForDeleteAsync([a, b], marked: true, Ct));
        Assert.Equal(1, await cache.SetMarkedForDeleteAsync([c], marked: false, Ct));

        var marked = await cache.GetMarkedForDeleteAsync(Ct);
        Assert.Equal(3, marked.Count);
        Assert.Equal([b, a], marked.Where(k => k.AccountId == _account));
        Assert.Contains(x, marked);

        cache.Dispose();
        _caches.Remove(cache);
        var reopened = await CreateCacheAsync();
        Assert.Equal(3, (await reopened.GetMarkedForDeleteAsync(Ct)).Count);
        Assert.True((await reopened.GetAsync(a, Ct))!.Local.MarkedForDelete);
        Assert.False((await reopened.GetAsync(c, Ct))!.Local.MarkedForDelete);
    }

    [Fact]
    public async Task Unknown_keys_and_an_empty_list_change_nothing()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, _account, Message(_account, "a"));

        Assert.Equal(0, await cache.SetMarkedForDeleteAsync([new MessageKey(_account, "missing"), new MessageKey(_other, "a")], marked: true, Ct));
        Assert.Equal(0, await cache.SetMarkedForDeleteAsync([], marked: true, Ct));
        Assert.Empty(await cache.GetMarkedForDeleteAsync(Ct));
    }

    [Fact]
    public async Task A_mark_goes_away_with_a_message_removed_from_the_server()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, _account, Message(_account, "a"), Message(_account, "b"));
        var a = new MessageKey(_account, "a");
        var b = new MessageKey(_account, "b");
        await cache.SetMarkedForDeleteAsync([a, b], marked: true, Ct);

        await cache.ApplySyncResultAsync(
            _account,
            Inbox,
            new SyncResult { Kind = SyncResultKind.Incremental, Removed = [a], NextCursor = "c2" },
            Ct);

        Assert.Equal([b], await cache.GetMarkedForDeleteAsync(Ct));
        // A removed message cannot be marked.
        Assert.Equal(0, await cache.SetMarkedForDeleteAsync([a], marked: true, Ct));

        // If the same message reappears it is not marked any more.
        await UpsertAsync(cache, _account, Message(_account, "a"));
        Assert.False((await cache.GetAsync(a, Ct))!.Local.MarkedForDelete);
    }

    [Fact]
    public async Task Setting_the_local_state_does_not_change_the_mark()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, _account, Message(_account, "a"));
        var a = new MessageKey(_account, "a");
        await cache.SetMarkedForDeleteAsync([a], marked: true, Ct);

        var current = (await cache.GetAsync(a, Ct))!;
        await cache.SetLocalStateAsync(a, current.Local with { MarkedForDelete = false, IsNew = false }, Ct);

        Assert.True((await cache.GetAsync(a, Ct))!.Local.MarkedForDelete);
    }
}
