using System.Collections;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests;

public sealed class SqliteMailboxCacheTests : IDisposable
{
    private const string Inbox = "INBOX";
    private const string Archive = "Archive";

    private readonly TempDirectory _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly ListLogger<SqliteMailboxCache> _logger = new();
    private readonly List<SqliteMailboxCache> _caches = [];
    private readonly AccountId _account = AccountId.New();
    private readonly AccountId _otherAccount = AccountId.New();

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
        var cache = new SqliteMailboxCache(DatabasePath, _time, _logger);
        _caches.Add(cache);
        await cache.InitializeAsync(Ct);
        return cache;
    }

    private MessageSummary Message(
        string id,
        string subject = "Subject",
        AccountId? account = null,
        int minutesAgo = 0,
        bool? isRead = false,
        string? fromAddress = "sender@example.org",
        string? fromName = "Sender",
        long? size = 100) => new()
        {
            Key = new MessageKey(account ?? _account, id),
            Subject = subject,
            From = fromAddress is null ? null : new MailAddress(fromName, fromAddress),
            To = [new MailAddress("Me", "me@example.org")],
            ReceivedUtc = _time.GetUtcNow().AddMinutes(-minutesAgo),
            SizeBytes = size,
            IsRead = isRead,
            IsFlagged = null,
            HasAttachments = true,
            InternetMessageId = "<" + id + "@example.org>",
            FolderIds = [Inbox],
            Headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["X-Spam"] = ["no"] },
        };

    private static SyncResult Incremental(IEnumerable<MessageSummary>? upserts = null, IEnumerable<MessageKey>? removed = null, string? cursor = "c1") =>
        new()
        {
            Kind = SyncResultKind.Incremental,
            Upserts = upserts?.ToArray() ?? [],
            Removed = removed?.ToArray() ?? [],
            NextCursor = cursor,
        };

    private static async Task<string[]> VisibleIdsAsync(SqliteMailboxCache cache, MessageQuery? query = null) =>
        (await cache.QueryAsync(query ?? new MessageQuery { SortBy = MessageSortField.Subject, Descending = false }, Ct))
            .Select(m => m.Summary.Key.ProviderMessageId)
            .ToArray();

    [Fact]
    public async Task Initialize_creates_schema_and_reports_statistics()
    {
        var cache = await CreateCacheAsync();
        await cache.InitializeAsync(Ct); // idempotent

        var statistics = await cache.GetStatisticsAsync(Ct);

        Assert.True(File.Exists(DatabasePath));
        Assert.Equal(CacheSchema.CurrentVersion, statistics.SchemaVersion);
        Assert.Equal(0, statistics.MessageCount);
        Assert.True(statistics.DatabaseSizeBytes > 0);
        var version = Version.Parse(statistics.SqliteVersion);
        Assert.True(version >= new Version(3, 50, 2), $"SQLite {statistics.SqliteVersion} is older than 3.50.2.");
    }

    [Fact]
    public async Task Incremental_upserts_report_new_then_updated_and_removals_soft_delete()
    {
        var cache = await CreateCacheAsync();

        var first = await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("b")]), Ct);
        var second = await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a", "Changed")], cursor: "c2"), Ct);
        var third = await cache.ApplySyncResultAsync(_account, Inbox, Incremental(removed: [new MessageKey(_account, "b")], cursor: "c3"), Ct);

        Assert.Equal(["a", "b"], first.NewlyDiscovered.Select(k => k.ProviderMessageId).Order());
        Assert.Empty(second.NewlyDiscovered);
        Assert.Equal(1, second.Updated);
        Assert.Equal(1, third.Removed);
        Assert.Equal(["a"], await VisibleIdsAsync(cache));
        Assert.Null(await cache.GetAsync(new MessageKey(_account, "b"), Ct));
        Assert.Equal("Changed", (await cache.GetAsync(new MessageKey(_account, "a"), Ct))!.Summary.Subject);
        Assert.Equal("c3", await cache.GetCursorAsync(_account, Inbox, Ct));
    }

    [Fact]
    public async Task Stored_summary_round_trips_including_unknown_states()
    {
        var cache = await CreateCacheAsync();
        var original = Message("a", isRead: null) with { SizeIsApproximate = true };

        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([original]), Ct);
        var loaded = (await cache.GetAsync(original.Key, Ct))!;

        Assert.Equal(original.Key, loaded.Summary.Key);
        Assert.Null(loaded.Summary.IsRead);
        Assert.Null(loaded.Summary.IsFlagged);
        Assert.True(loaded.Summary.HasAttachments);
        Assert.True(loaded.Summary.SizeIsApproximate);
        Assert.Equal(100, loaded.Summary.SizeBytes);
        Assert.Equal(original.ReceivedUtc, loaded.Summary.ReceivedUtc);
        Assert.Equal(original.From, loaded.Summary.From);
        Assert.Equal(original.To, loaded.Summary.To);
        Assert.Equal([Inbox], loaded.Summary.FolderIds);
        Assert.Equal(["no"], loaded.Summary.Headers["x-spam"]);
        Assert.Equal(original.InternetMessageId, loaded.Summary.InternetMessageId);
        Assert.Equal(_time.GetUtcNow(), loaded.Local.FirstSeenUtc);
    }

    [Fact]
    public async Task Reappearing_message_is_not_new_and_keeps_local_state()
    {
        var cache = await CreateCacheAsync();
        var key = new MessageKey(_account, "a");
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")]), Ct);
        var firstSeen = _time.GetUtcNow();
        await cache.SetLocalStateAsync(key, new LocalMessageState { HighlightColor = "#FF0000", Categories = ["work"] }, Ct);
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental(removed: [key]), Ct);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")]), Ct);

        Assert.Empty(result.NewlyDiscovered);
        Assert.Equal(1, result.Updated);
        var cached = (await cache.GetAsync(key, Ct))!;
        Assert.Equal("#FF0000", cached.Local.HighlightColor);
        Assert.Equal(["work"], cached.Local.Categories);
        Assert.Equal(firstSeen, cached.Local.FirstSeenUtc);
    }

    [Fact]
    public async Task Complete_snapshot_prunes_only_messages_missing_from_the_scope()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("b"), Message("c")]), Ct);
        await cache.ApplySyncResultAsync(_account, Archive, Incremental([Message("c")]), Ct);
        await cache.ApplySyncResultAsync(_otherAccount, Inbox, Incremental([Message("x", account: _otherAccount)]), Ct);

        var result = await cache.ApplySyncResultAsync(_account, Inbox, new SyncResult
        {
            Kind = SyncResultKind.CompleteSnapshot,
            Upserts = [Message("d")],
            CompleteIdSet = ["a"],
            NextCursor = "snap",
        }, Ct);

        // b is gone everywhere; c left the inbox but is still in the archive scope.
        Assert.Equal(1, result.Removed);
        Assert.Equal(["d"], result.NewlyDiscovered.Select(k => k.ProviderMessageId));
        Assert.Equal(["a", "c", "d", "x"], (await VisibleIdsAsync(cache)).Order());
        Assert.Equal(["a", "d"], (await VisibleIdsAsync(cache, new MessageQuery { FolderId = Inbox, Accounts = [_account] })).Order());
        Assert.Equal(["c"], await VisibleIdsAsync(cache, new MessageQuery { FolderId = Archive }));
    }

    [Fact]
    public async Task Retain_scopes_drops_unmonitored_scopes_their_cursors_and_messages_only_in_them()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("shared")], cursor: "inbox-c"), Ct);
        await cache.ApplySyncResultAsync(_account, Archive, Incremental([Message("b"), Message("shared")], cursor: "archive-c"), Ct);
        await cache.ApplySyncResultAsync(_account, "Projects", Incremental([Message("p", isRead: false)], cursor: "projects-c"), Ct);
        await cache.ApplySyncResultAsync(_otherAccount, Archive, Incremental([Message("x", account: _otherAccount)], cursor: "other-c"), Ct);

        var removed = await cache.RetainScopesAsync(_account, [Inbox], Ct);

        Assert.Equal(2, removed); // b and p; "shared" is still in the inbox
        Assert.Equal(["a", "shared"], (await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_account] })).Order());
        Assert.Equal(2, await cache.CountAsync(new MessageQuery { Accounts = [_account], UnreadOnly = true }, Ct));
        Assert.Empty(await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_account], FolderId = Archive }));
        Assert.Equal("inbox-c", await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.Null(await cache.GetCursorAsync(_account, Archive, Ct));
        Assert.Null(await cache.GetCursorAsync(_account, "Projects", Ct));

        // Other accounts are untouched, and a repeated call is a no-op.
        Assert.Equal(["x"], await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_otherAccount] }));
        Assert.Equal("other-c", await cache.GetCursorAsync(_otherAccount, Archive, Ct));
        Assert.Equal(0, await cache.RetainScopesAsync(_account, [Inbox], Ct));

        // A folder monitored again starts a fresh listing and its messages come back.
        await cache.ApplySyncResultAsync(_account, Archive, Incremental([Message("b")], cursor: "archive-2"), Ct);
        Assert.Equal(["a", "b", "shared"], (await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_account] })).Order());
    }

    [Fact]
    public async Task Partial_result_never_removes_anything()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("b"), Message("c")]), Ct);

        var result = await cache.ApplySyncResultAsync(_account, Inbox, new SyncResult
        {
            Kind = SyncResultKind.Partial,
            Upserts = [Message("a")],
            Removed = [new MessageKey(_account, "b")],
            CompleteIdSet = ["a"],
            NextCursor = "page2",
        }, Ct);

        Assert.Equal(0, result.Removed);
        Assert.Equal(["a", "b", "c"], (await VisibleIdsAsync(cache)).Order());
        Assert.Equal(["a", "b", "c"], (await VisibleIdsAsync(cache, new MessageQuery { FolderId = Inbox })).Order());
        Assert.Equal("page2", await cache.GetCursorAsync(_account, Inbox, Ct));
    }

    [Fact]
    public async Task Cursor_invalid_only_clears_the_scope_cursor()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")], cursor: "inbox-cursor"), Ct);
        await cache.ApplySyncResultAsync(_account, Archive, Incremental([Message("b")], cursor: "archive-cursor"), Ct);

        var result = await cache.ApplySyncResultAsync(_account, Inbox, new SyncResult
        {
            Kind = SyncResultKind.CursorInvalid,
            Upserts = [Message("z")],
            Removed = [new MessageKey(_account, "a")],
            NextCursor = "ignored",
        }, Ct);

        Assert.Empty(result.NewlyDiscovered);
        Assert.Equal(0, result.Removed);
        Assert.Null(await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.Equal("archive-cursor", await cache.GetCursorAsync(_account, Archive, Ct));
        Assert.Equal(["a", "b"], (await VisibleIdsAsync(cache)).Order());
    }

    [Fact]
    public async Task Null_next_cursor_deletes_the_stored_cursor()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")], cursor: "c1"), Ct);

        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("b")], cursor: null), Ct);

        Assert.Null(await cache.GetCursorAsync(_account, Inbox, Ct));
    }

    [Fact]
    public async Task Failure_mid_apply_rolls_back_messages_and_cursor()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")], cursor: "old"), Ct);
        var tooLongId = new string('x', 5000); // violates the provider_id length CHECK constraint

        await Assert.ThrowsAsync<SqliteException>(() => cache.ApplySyncResultAsync(
            _account, Inbox, Incremental([Message("b"), Message(tooLongId)], removed: [new MessageKey(_account, "a")], cursor: "new"), Ct));

        Assert.Equal("old", await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.Equal(["a"], await VisibleIdsAsync(cache));
    }

    [Fact]
    public async Task Cancellation_mid_apply_rolls_back_messages_and_cursor()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")], cursor: "old"), Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var upserts = new CancellingList([Message("b"), Message("c"), Message("d")], cts, cancelAtIndex: 1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ApplySyncResultAsync(
            _account, Inbox, new SyncResult { Kind = SyncResultKind.Incremental, Upserts = upserts, NextCursor = "new" }, cts.Token));

        Assert.Equal("old", await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.Equal(["a"], await VisibleIdsAsync(cache));
    }

    [Fact]
    public async Task Results_with_keys_of_another_account_are_rejected()
    {
        var cache = await CreateCacheAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => cache.ApplySyncResultAsync(
            _account, Inbox, Incremental([Message("a", account: _otherAccount)]), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.ApplySyncResultAsync(
            _account, Inbox, Incremental(removed: [new MessageKey(_otherAccount, "a")]), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.ApplySyncResultAsync(
            _account, Inbox, new SyncResult { Kind = SyncResultKind.CompleteSnapshot }, Ct));
    }

    [Fact]
    public async Task Query_filters_by_account_folder_and_unread()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([
            Message("read", isRead: true),
            Message("unread", isRead: false),
            Message("unknown", isRead: null),
        ]), Ct);
        await cache.ApplySyncResultAsync(_otherAccount, Archive, Incremental([Message("other", account: _otherAccount)]), Ct);

        Assert.Equal(["read", "unknown", "unread"], (await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_account] })).Order());
        Assert.Equal(["other"], await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_otherAccount, _otherAccount] }));
        Assert.Equal(["unknown", "unread"], (await VisibleIdsAsync(cache, new MessageQuery { Accounts = [_account], UnreadOnly = true })).Order());
        Assert.Equal(["other"], await VisibleIdsAsync(cache, new MessageQuery { FolderId = Archive }));
        Assert.Empty(await VisibleIdsAsync(cache, new MessageQuery { FolderId = "missing" }));
        Assert.Equal(4, await cache.CountAsync(new MessageQuery(), Ct));
        Assert.Equal(3, await cache.CountAsync(new MessageQuery { UnreadOnly = true }, Ct));
    }

    [Fact]
    public async Task Search_escapes_like_wildcards_and_is_case_insensitive()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([
            Message("percent", "100% sure"),
            Message("digits", "1000 sure"),
            Message("underscore", "a_b"),
            Message("plain", "axb"),
            Message("backslash", @"path\to"),
            Message("unicode", "ŽLUŤOUČKÝ kůň"),
            Message("sender", "hello", fromAddress: "Boss@Example.COM", fromName: "The Boss"),
        ]), Ct);

        Assert.Equal(["percent"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "%" }));
        Assert.Equal(["underscore"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "_" }));
        Assert.Equal(["backslash"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "\\" }));
        Assert.Equal(["unicode"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "žluťoučký" }));
        Assert.Equal(["sender"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "boss@example" }));
        Assert.Equal(["sender"], await VisibleIdsAsync(cache, new MessageQuery { SearchText = "the BOSS" }));
        Assert.Equal(7, (await VisibleIdsAsync(cache, new MessageQuery { SearchText = "   " })).Length);
    }

    [Theory]
    [InlineData("' OR 1=1 --")]
    [InlineData("\"; DROP TABLE messages; --")]
    [InlineData("%' OR '1'='1")]
    [InlineData("$search")]
    public async Task Sql_injection_in_search_text_is_inert(string attack)
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a", "harmless")]), Ct);

        var results = await VisibleIdsAsync(cache, new MessageQuery { SearchText = attack });

        Assert.Empty(results);
        Assert.Equal(1, await cache.CountAsync(new MessageQuery(), Ct));
        Assert.Equal(1, (await cache.GetStatisticsAsync(Ct)).MessageCount);
    }

    [Fact]
    public async Task Sorting_paging_and_stable_tiebreak()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([
            Message("m1", "beta", minutesAgo: 30, size: 300, fromAddress: "c@x.org"),
            Message("m2", "Alpha", minutesAgo: 10, size: null, fromAddress: "a@x.org"),
            Message("m3", "gamma", minutesAgo: 20, size: 100, fromAddress: "B@x.org"),
            Message("m4", "same", minutesAgo: 5, size: 50),
            Message("m5", "same", minutesAgo: 5, size: 50),
        ]), Ct);

        Assert.Equal(["m5", "m4", "m2", "m3", "m1"], await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.ReceivedUtc, Descending = true }));
        Assert.Equal(["m1", "m3", "m2", "m4", "m5"], await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.ReceivedUtc, Descending = false }));
        Assert.Equal(["m2", "m1", "m3", "m4", "m5"], await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Subject, Descending = false }));
        Assert.Equal(["m2", "m3", "m1"], (await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Sender, Descending = false }))
            .Where(id => id is "m1" or "m2" or "m3"));
        Assert.Equal(["m2", "m4", "m5", "m3", "m1"], await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Size, Descending = false }));

        // Equal sort keys are ordered by (account_id, provider_id), so pages never overlap.
        var page1 = await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Subject, Descending = true, Limit = 2 });
        var page2 = await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Subject, Descending = true, Offset = 2, Limit = 2 });
        var page3 = await VisibleIdsAsync(cache, new MessageQuery { SortBy = MessageSortField.Subject, Descending = true, Offset = 4, Limit = 2 });
        Assert.Equal(["m5", "m4"], page1);
        Assert.Equal(["m3", "m1"], page2);
        Assert.Equal(["m2"], page3);

        Assert.Empty(await VisibleIdsAsync(cache, new MessageQuery { Limit = 0 }));
        Assert.Equal(5, (await VisibleIdsAsync(cache, new MessageQuery { Limit = int.MaxValue, Offset = -5 })).Length);
    }

    [Fact]
    public async Task Notified_ledger_deduplicates_across_restarts()
    {
        var cache = await CreateCacheAsync();
        var a = new MessageKey(_account, "a");
        var b = new MessageKey(_account, "b");

        var first = await cache.MarkNotifiedAsync([a, b], Ct);
        var second = await cache.MarkNotifiedAsync([a, b, new MessageKey(_account, "c")], Ct);
        cache.Dispose();
        _caches.Remove(cache);
        var restarted = await CreateCacheAsync();
        var third = await restarted.MarkNotifiedAsync([a, b, new MessageKey(_account, "c"), new MessageKey(_otherAccount, "a")], Ct);

        Assert.Equal([a, b], first);
        Assert.Equal([new MessageKey(_account, "c")], second);
        Assert.Equal([new MessageKey(_otherAccount, "a")], third);
        Assert.Empty(await restarted.MarkNotifiedAsync([], Ct));
    }

    [Fact]
    public async Task Status_round_trips_and_truncates_long_errors()
    {
        var cache = await CreateCacheAsync();
        var status = new AccountRuntimeStatus
        {
            AccountId = _account,
            State = AccountConnectionState.Error,
            Authentication = AuthenticationStatus.InteractionRequired,
            LastAttemptUtc = _time.GetUtcNow(),
            LastSuccessUtc = _time.GetUtcNow().AddHours(-1),
            NextScheduledUtc = null,
            LastError = new string('e', 5000),
            ConsecutiveFailures = 3,
        };

        Assert.Null(await cache.GetStatusAsync(_account, Ct));
        await cache.SetStatusAsync(status, Ct);
        await cache.SetStatusAsync(status with { ConsecutiveFailures = 4 }, Ct);
        var loaded = (await cache.GetStatusAsync(_account, Ct))!;

        Assert.Equal(AccountConnectionState.Error, loaded.State);
        Assert.Equal(AuthenticationStatus.InteractionRequired, loaded.Authentication);
        Assert.Equal(status.LastAttemptUtc, loaded.LastAttemptUtc);
        Assert.Equal(status.LastSuccessUtc, loaded.LastSuccessUtc);
        Assert.Null(loaded.NextScheduledUtc);
        Assert.Equal(SqliteMailboxCache.MaxErrorLength, loaded.LastError!.Length);
        Assert.Equal(4, loaded.ConsecutiveFailures);
        Assert.Null(await cache.GetStatusAsync(_otherAccount, Ct));
    }

    [Fact]
    public async Task Operation_state_is_recorded_without_removing_messages()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("b")]), Ct);
        var keys = new[] { new MessageKey(_account, "a"), new MessageKey(_account, "unknown") };

        await cache.RecordOperationStateAsync(keys, MessageOperationKind.MoveToTrash, OperationState.Ambiguous, Ct);
        await cache.RecordOperationStateAsync([], MessageOperationKind.MoveToTrash, OperationState.Confirmed, Ct);

        var a = (await cache.GetAsync(keys[0], Ct))!;
        Assert.Equal(MessageOperationKind.MoveToTrash, a.Local.LastOperationKind);
        Assert.Equal(OperationState.Ambiguous, a.Local.LastOperationState);
        Assert.Null((await cache.GetAsync(new MessageKey(_account, "b"), Ct))!.Local.LastOperationState);
        Assert.Equal(2, await cache.CountAsync(new MessageQuery(), Ct));
    }

    [Fact]
    public async Task Local_state_round_trips()
    {
        var cache = await CreateCacheAsync();
        var key = new MessageKey(_account, "a");
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")]), Ct);

        await cache.SetLocalStateAsync(key, new LocalMessageState
        {
            HighlightColor = "#00FF00",
            Categories = ["x", "y"],
            MatchedRules = ["rule 1"],
            LastOperationKind = MessageOperationKind.Flag,
            LastOperationState = OperationState.Confirmed,
            FirstSeenUtc = DateTimeOffset.UnixEpoch, // owned by the cache; must be ignored
        }, Ct);
        await cache.SetLocalStateAsync(new MessageKey(_account, "missing"), new LocalMessageState(), Ct);

        var local = (await cache.GetAsync(key, Ct))!.Local;
        Assert.Equal("#00FF00", local.HighlightColor);
        Assert.Equal(["x", "y"], local.Categories);
        Assert.Equal(["rule 1"], local.MatchedRules);
        Assert.Equal(MessageOperationKind.Flag, local.LastOperationKind);
        Assert.Equal(OperationState.Confirmed, local.LastOperationState);
        Assert.Equal(_time.GetUtcNow(), local.FirstSeenUtc);
    }

    [Fact]
    public async Task Delete_account_data_removes_only_that_account()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")], cursor: "c"), Ct);
        await cache.ApplySyncResultAsync(_otherAccount, Inbox, Incremental([Message("a", account: _otherAccount)], cursor: "c"), Ct);
        await cache.MarkNotifiedAsync([new MessageKey(_account, "a"), new MessageKey(_otherAccount, "a")], Ct);
        await cache.SetStatusAsync(new AccountRuntimeStatus { AccountId = _account }, Ct);
        await cache.SetStatusAsync(new AccountRuntimeStatus { AccountId = _otherAccount }, Ct);

        await cache.DeleteAccountDataAsync(_account, Ct);

        Assert.Equal(0, await cache.CountAsync(new MessageQuery { Accounts = [_account] }, Ct));
        Assert.Equal(1, await cache.CountAsync(new MessageQuery { Accounts = [_otherAccount] }, Ct));
        Assert.Null(await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.Equal("c", await cache.GetCursorAsync(_otherAccount, Inbox, Ct));
        Assert.Null(await cache.GetStatusAsync(_account, Ct));
        Assert.NotNull(await cache.GetStatusAsync(_otherAccount, Ct));
        Assert.Equal([new MessageKey(_account, "a")], await cache.MarkNotifiedAsync([new MessageKey(_account, "a"), new MessageKey(_otherAccount, "a")], Ct));
    }

    [Fact]
    public async Task Cleanup_respects_retention_for_removed_messages_and_ledger()
    {
        var cache = await CreateCacheAsync();
        var a = new MessageKey(_account, "a");
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a"), Message("b")]), Ct);
        await cache.MarkNotifiedAsync([a], Ct);
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental(removed: [a]), Ct);

        _time.Advance(TimeSpan.FromDays(10));
        Assert.Equal(0, await cache.CleanupAsync(TimeSpan.FromDays(30), Ct));

        _time.Advance(TimeSpan.FromDays(21));
        Assert.Equal(1, await cache.CleanupAsync(TimeSpan.FromDays(30), Ct)); // message row only; ledger kept for 90 days
        Assert.Empty(await cache.MarkNotifiedAsync([a], Ct));

        _time.Advance(TimeSpan.FromDays(60));
        Assert.Equal(1, await cache.CleanupAsync(TimeSpan.FromDays(30), vacuum: true, Ct)); // ledger row of the deleted message
        Assert.Equal([a], await cache.MarkNotifiedAsync([a], Ct));
        Assert.Equal(1, await cache.CountAsync(new MessageQuery(), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cache.CleanupAsync(TimeSpan.FromDays(-1), Ct));
    }

    [Fact]
    public async Task Garbage_database_file_is_moved_aside_and_recreated()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var garbage = new byte[8192];
        new Random(42).NextBytes(garbage);
        await File.WriteAllBytesAsync(DatabasePath, garbage, Ct);

        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")]), Ct);

        var aside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!, "cache.db.corrupt-*"));
        Assert.Equal(garbage, await File.ReadAllBytesAsync(aside, Ct));
        Assert.Equal(1, await cache.CountAsync(new MessageQuery(), Ct));
    }

    [Fact]
    public async Task Database_from_a_newer_schema_is_moved_aside()
    {
        var cache = await CreateCacheAsync();
        await cache.ApplySyncResultAsync(_account, Inbox, Incremental([Message("a")]), Ct);
        cache.Dispose();
        _caches.Remove(cache);
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE schema_version SET version = 7;";
            await command.ExecuteNonQueryAsync(Ct);
        }

        var reopened = await CreateCacheAsync();

        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!, "cache.db.newer-v7-*"));
        Assert.Equal(0, await reopened.CountAsync(new MessageQuery(), Ct));
        Assert.Equal(CacheSchema.CurrentVersion, (await reopened.GetStatisticsAsync(Ct)).SchemaVersion);
    }

    [Fact]
    public async Task Methods_initialize_lazily()
    {
        var cache = new SqliteMailboxCache(DatabasePath, _time, _logger);
        _caches.Add(cache);

        Assert.Null(await cache.GetCursorAsync(_account, Inbox, Ct));
        Assert.True(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task Concurrent_writers_do_not_conflict()
    {
        var cache = await CreateCacheAsync();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            cache.ApplySyncResultAsync(_account, "scope" + i, Incremental(Enumerable.Range(0, 25).Select(j => Message($"{i}-{j}"))), Ct)));

        Assert.Equal(200, await cache.CountAsync(new MessageQuery(), Ct));
    }

    /// <summary>List that cancels a token while the cache iterates it for the second time (the apply loop).</summary>
    private sealed class CancellingList(IReadOnlyList<MessageSummary> items, CancellationTokenSource cts, int cancelAtIndex) : IReadOnlyList<MessageSummary>
    {
        private int _enumerations;

        public int Count => items.Count;

        public MessageSummary this[int index] => items[index];

        public IEnumerator<MessageSummary> GetEnumerator()
        {
            var enumeration = Interlocked.Increment(ref _enumerations);
            for (var i = 0; i < items.Count; i++)
            {
                if (enumeration >= 2 && i == cancelAtIndex)
                {
                    cts.Cancel();
                }

                yield return items[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
