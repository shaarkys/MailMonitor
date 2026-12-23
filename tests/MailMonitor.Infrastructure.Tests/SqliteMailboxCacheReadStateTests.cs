using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

/// <summary>Local read state and the "new" flag of the SQLite cache (schema v3).</summary>
public sealed class SqliteMailboxCacheReadStateTests : IDisposable
{
    private const string Inbox = "INBOX";

    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly List<SqliteMailboxCache> _caches = [];
    private readonly AccountId _account = AccountId.New();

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

    private MessageSummary Message(string id, bool? isRead) => new()
    {
        Key = new MessageKey(_account, id),
        Subject = "Subject " + id,
        ReceivedUtc = _time.GetUtcNow(),
        IsRead = isRead,
        FolderIds = [Inbox],
    };

    private MessageKey Key(string id) => new(_account, id);

    private async Task UpsertAsync(SqliteMailboxCache cache, params MessageSummary[] messages) =>
        await cache.ApplySyncResultAsync(
            _account,
            Inbox,
            new SyncResult { Kind = SyncResultKind.Incremental, Upserts = messages, NextCursor = "c1" },
            Ct);

    private static async Task<string[]> IdsAsync(SqliteMailboxCache cache, MessageQuery query) =>
        [.. (await cache.QueryAsync(query with { SortBy = MessageSortField.Subject, Descending = false }, Ct))
            .Select(m => m.Summary.Key.ProviderMessageId)];

    [Fact]
    public async Task Version2_database_is_migrated_with_no_local_read_state_and_nothing_new()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            var statements = new List<string> { CacheSchema.CreateVersionTable };
            statements.AddRange(CacheSchema.Migrations.Where(m => m.Version <= 2).SelectMany(m => m.Statements));
            statements.Add("INSERT INTO schema_version (id, version) VALUES (1, 2);");
            statements.Add(
                "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, is_read) " +
                $"VALUES ('{_account}', 'pop', 'Pop message', 1, 1, 1, NULL), ('{_account}', 'seen', 'Seen message', 1, 1, 1, 1);");
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(Ct);
            }
        }

        var cache = await CreateCacheAsync();

        Assert.True(CacheSchema.CurrentVersion >= 3);
        Assert.Equal(CacheSchema.CurrentVersion, (await cache.GetStatisticsAsync(Ct)).SchemaVersion);
        var pop = (await cache.GetAsync(Key("pop"), Ct))!;
        Assert.Null(pop.Local.LocalRead);
        Assert.False(pop.Local.IsNew);
        Assert.False(pop.IsEffectivelyRead);
        Assert.True((await cache.GetAsync(Key("seen"), Ct))!.IsEffectivelyRead);
        Assert.Equal(0, await cache.CountAsync(new MessageQuery { NewOnly = true }, Ct));

        // The new columns work on the migrated database.
        await cache.SetLocalReadAsync([Key("pop")], read: true, Ct);
        Assert.True((await cache.GetAsync(Key("pop"), Ct))!.IsEffectivelyRead);
    }

    [Fact]
    public async Task Effective_read_state_drives_the_read_filters_and_counts()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(
            cache,
            Message("a-pop-unknown", isRead: null),
            Message("b-pop-local", isRead: null),
            Message("c-imap-unread", isRead: false),
            Message("d-imap-read", isRead: true),
            Message("e-imap-read-unread-locally", isRead: true));
        await cache.SetLocalReadAsync([Key("b-pop-local")], read: true, Ct);
        await cache.SetLocalReadAsync([Key("e-imap-read-unread-locally")], read: false, Ct);

        Assert.Equal(
            ["a-pop-unknown", "c-imap-unread", "e-imap-read-unread-locally"],
            await IdsAsync(cache, new MessageQuery { UnreadOnly = true }));
        Assert.Equal(["b-pop-local", "d-imap-read"], await IdsAsync(cache, new MessageQuery { ReadMessagesOnly = true }));
        Assert.Equal(3, await cache.CountAsync(new MessageQuery { Accounts = [_account], UnreadOnly = true }, Ct));

        var local = (await cache.GetAsync(Key("b-pop-local"), Ct))!;
        Assert.True(local.Local.LocalRead);
        Assert.Null(local.Summary.IsRead);
        Assert.True(local.IsEffectivelyRead);

        // Clearing the override falls back to the server state (unknown = unread).
        await cache.SetLocalReadAsync([Key("b-pop-local")], read: null, Ct);
        Assert.False((await cache.GetAsync(Key("b-pop-local"), Ct))!.IsEffectivelyRead);
    }

    [Fact]
    public async Task Local_read_state_survives_a_restart_and_unchanged_server_state()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, Message("pop", isRead: null), Message("imap", isRead: false));
        Assert.Equal(2, await cache.SetLocalReadAsync([Key("pop"), Key("imap")], read: true, Ct));
        cache.Dispose();
        _caches.Remove(cache);

        var reopened = await CreateCacheAsync();
        await UpsertAsync(reopened, Message("pop", isRead: null), Message("imap", isRead: false));

        Assert.True((await reopened.GetAsync(Key("pop"), Ct))!.IsEffectivelyRead);
        Assert.True((await reopened.GetAsync(Key("imap"), Ct))!.IsEffectivelyRead);
        Assert.Equal(0, await reopened.CountAsync(new MessageQuery { UnreadOnly = true }, Ct));
    }

    [Theory]
    [InlineData(false, true, true)] // another client read it: the server wins
    [InlineData(true, false, false)] // another client marked it unread again: the server wins
    [InlineData(null, false, false)] // the server state became known
    public async Task A_server_read_state_change_clears_the_local_override(bool? before, bool after, bool expectedRead)
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, Message("m", isRead: before));
        await cache.SetLocalReadAsync([Key("m")], read: !expectedRead, Ct);

        await UpsertAsync(cache, Message("m", isRead: after));

        var message = (await cache.GetAsync(Key("m"), Ct))!;
        Assert.Null(message.Local.LocalRead);
        Assert.Equal(expectedRead, message.IsEffectivelyRead);
    }

    [Fact]
    public async Task New_flag_is_set_only_by_MarkNew_and_only_for_unread_messages()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, Message("unread", isRead: false), Message("read", isRead: true), Message("pop", isRead: null));

        // Inserting alone never makes a message new (the sync coordinator decides about initial listings).
        Assert.Equal(0, await cache.CountAsync(new MessageQuery { NewOnly = true }, Ct));

        Assert.Equal(2, await cache.MarkNewAsync([Key("unread"), Key("read"), Key("pop")], Ct));
        Assert.Equal(["pop", "unread"], await IdsAsync(cache, new MessageQuery { NewOnly = true }));
        Assert.True((await cache.GetAsync(Key("pop"), Ct))!.Local.IsNew);
        Assert.Equal(0, await cache.MarkNewAsync([Key("pop")], Ct));
    }

    [Fact]
    public async Task New_flag_is_cleared_by_reading_locally_or_on_the_server_and_by_acknowledging()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(
            cache,
            Message("local", isRead: null),
            Message("server", isRead: false),
            Message("unread-again", isRead: false),
            Message("ack-one", isRead: false),
            Message("ack-all", isRead: false));
        await cache.MarkNewAsync([Key("local"), Key("server"), Key("unread-again"), Key("ack-one"), Key("ack-all")], Ct);

        await cache.SetLocalReadAsync([Key("local")], read: true, Ct);
        await UpsertAsync(cache, Message("server", isRead: true));
        await cache.SetLocalReadAsync([Key("unread-again")], read: false, Ct);

        Assert.Equal(["ack-all", "ack-one", "unread-again"], await IdsAsync(cache, new MessageQuery { NewOnly = true }));

        Assert.Equal(1, await cache.ClearNewAsync([Key("ack-one")], Ct));
        Assert.Equal(["ack-all", "unread-again"], await IdsAsync(cache, new MessageQuery { NewOnly = true }));
        Assert.False((await cache.GetAsync(Key("ack-one"), Ct))!.IsEffectivelyRead);

        Assert.Equal(2, await cache.ClearAllNewAsync(Ct));
        Assert.Equal(0, await cache.CountAsync(new MessageQuery { NewOnly = true }, Ct));
    }

    [Fact]
    public async Task A_message_moved_to_another_monitored_folder_keeps_its_local_read_state_and_is_not_new()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(
            cache,
            Message("inbox-read", isRead: false) with { InternetMessageId = "<read@example.test>" },
            Message("inbox-seen", isRead: false) with { InternetMessageId = "<seen@example.test>" });
        await cache.SetLocalReadAsync([Key("inbox-read")], read: true, Ct);
        await cache.ApplySyncResultAsync(
            _account,
            Inbox,
            new SyncResult { Kind = SyncResultKind.Incremental, Removed = [Key("inbox-read"), Key("inbox-seen")], NextCursor = "c2" },
            Ct);

        // Found later in another folder under a new key (IMAP keys include the folder).
        _time.Advance(TimeSpan.FromMinutes(1));
        await cache.ApplySyncResultAsync(
            _account,
            "Archive",
            new SyncResult
            {
                Kind = SyncResultKind.Incremental,
                Upserts =
                [
                    Message("archive-read", isRead: false) with { InternetMessageId = "<read@example.test>", FolderIds = ["Archive"] },
                    Message("archive-seen", isRead: false) with { InternetMessageId = "<seen@example.test>", FolderIds = ["Archive"] },
                ],
                NextCursor = "a1",
            },
            Ct);

        Assert.Equal(0, await cache.MarkNewAsync([Key("archive-read"), Key("archive-seen")], Ct));
        var moved = (await cache.GetAsync(Key("archive-read"), Ct))!;
        Assert.True(moved.Local.LocalRead);
        Assert.True(moved.IsEffectivelyRead);
        var seen = (await cache.GetAsync(Key("archive-seen"), Ct))!;
        Assert.Null(seen.Local.LocalRead);
        Assert.False(seen.Local.IsNew);
    }

    [Fact]
    public async Task Two_new_deliveries_with_the_same_message_id_are_both_new()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(
            cache,
            Message("direct", isRead: false) with { InternetMessageId = "<same@example.test>" },
            Message("via-list", isRead: false) with { InternetMessageId = "<same@example.test>" });

        Assert.Equal(2, await cache.MarkNewAsync([Key("direct"), Key("via-list")], Ct));
    }

    [Fact]
    public async Task Removed_messages_are_not_marked_new()
    {
        var cache = await CreateCacheAsync();
        await UpsertAsync(cache, Message("gone", isRead: false));
        await cache.ApplySyncResultAsync(
            _account,
            Inbox,
            new SyncResult { Kind = SyncResultKind.Incremental, Removed = [Key("gone")], NextCursor = "c2" },
            Ct);

        Assert.Equal(0, await cache.MarkNewAsync([Key("gone")], Ct));
    }
}
