using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Rules;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Infrastructure.Tests.Rules;

public sealed class SqliteRuleStoreTests : IDisposable
{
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

    [Fact]
    public async Task Annotations_RoundTrip_AndAppearInCachedMessages()
    {
        var (cache, store) = await CreateAsync();
        var key = await AddMessagesAsync(cache, "m1");
        var annotation = Annotation(key[0], "hash1") with
        {
            HighlightColor = "#FF8800",
            Categories = ["Work", "Ahoj ěščř"],
            MatchedRuleIds = [Guid.NewGuid()],
            MatchedRuleNames = ["Boss"],
            SuppressNotification = true,
            SoundRequested = true,
            SoundName = "chime",
        };

        await store.SaveAsync([annotation], Ct);

        var loaded = await store.GetAsync(key[0], Ct);
        Assert.NotNull(loaded);
        Assert.True(annotation.HasSameContent(loaded));
        Assert.Equal(annotation.EvaluatedUtc, loaded.EvaluatedUtc);

        var cached = await cache.GetAsync(key[0], Ct);
        Assert.Equal("#FF8800", cached!.Local.HighlightColor);
        Assert.Equal(["Work", "Ahoj ěščř"], cached.Local.Categories);
        Assert.Equal(["Boss"], cached.Local.MatchedRules);
        var listed = Assert.Single(await cache.QueryAsync(new MessageQuery(), Ct));
        Assert.Equal("#FF8800", listed.Local.HighlightColor);
    }

    [Fact]
    public async Task Annotations_OfUnknownMessages_AreIgnored_AndRemovedWithTheMessage()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        var unknown = new MessageKey(_account, "nope");

        await store.SaveAsync([Annotation(keys[0], "h"), Annotation(unknown, "h")], Ct);

        Assert.Null(await store.GetAsync(unknown, Ct));
        Assert.NotNull(await store.GetAsync(keys[0], Ct));

        // Snapshot without the message soft-removes it; cleanup deletes it and the annotation cascades.
        await cache.ApplySyncResultAsync(_account, "INBOX", new SyncResult { Kind = SyncResultKind.CompleteSnapshot, CompleteIdSet = [], NextCursor = "c2" }, Ct);
        _time.Advance(TimeSpan.FromDays(2));
        await cache.CleanupAsync(TimeSpan.FromDays(1), Ct);
        Assert.Null(await store.GetAsync(keys[0], Ct));
    }

    [Fact]
    public async Task StaleKeys_AreMissingOrOutdated_NewestFirst_AndClearRemovesEverything()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "old", "mid", "new");
        await store.SaveAsync([Annotation(keys[1], "current"), Annotation(keys[0], "outdated")], Ct);

        var stale = await store.GetStaleKeysAsync("current", null, 10, Ct);
        Assert.Equal([keys[2], keys[0]], stale);
        Assert.Equal([keys[2]], await store.GetStaleKeysAsync("current", null, 1, Ct));
        Assert.Empty(await store.GetStaleKeysAsync("current", AccountId.New(), 10, Ct));

        await store.ClearAsync(Ct);
        Assert.Equal(3, (await store.GetStaleKeysAsync("current", _account, 10, Ct)).Count);
    }

    [Fact]
    public async Task History_IsQueryablePerRuleAndAccount_NewestFirst()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        var ruleA = Guid.NewGuid();
        var ruleB = Guid.NewGuid();

        await store.AppendAsync([Entry(ruleA, keys[0], RuleHistoryOutcome.Executed), Entry(ruleB, keys[0], RuleHistoryOutcome.Skipped, "ReadOnlyAccount")], Ct);
        await store.AppendAsync([Entry(ruleA, keys[0], RuleHistoryOutcome.Failed, "CapabilityMissing")], Ct);

        var all = await store.QueryAsync(new RuleHistoryQuery(), Ct);
        Assert.Equal([RuleHistoryOutcome.Failed, RuleHistoryOutcome.Skipped, RuleHistoryOutcome.Executed], all.Select(e => e.Outcome));
        Assert.Equal(2, (await store.QueryAsync(new RuleHistoryQuery { RuleId = ruleA }, Ct)).Count);
        Assert.Empty(await store.QueryAsync(new RuleHistoryQuery { AccountId = AccountId.New() }, Ct));
        var first = all[^1];
        Assert.Equal(keys[0], first.Message);
        Assert.Equal(RuleActionKind.MoveToTrash, first.Action);
        Assert.Equal("Subject", first.Subject);

        await store.ClearAsync(ruleA, Ct);
        Assert.Single(await store.QueryAsync(new RuleHistoryQuery(), Ct));
        await store.ClearAsync((Guid?)null, Ct);
        Assert.Empty(await store.QueryAsync(new RuleHistoryQuery(), Ct));
    }

    [Fact]
    public async Task History_RetentionBoundsCountAndAge_AndTruncatesSubjects()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        var rule = Guid.NewGuid();

        await store.AppendAsync([Entry(rule, keys[0], RuleHistoryOutcome.Executed) with { TimeUtc = _time.GetUtcNow() - TimeSpan.FromDays(31) }], Ct);
        await store.AppendAsync(
            [.. Enumerable.Range(0, SqliteRuleStore.MaxHistoryEntries + 10).Select(_ => Entry(rule, keys[0], RuleHistoryOutcome.Simulated))],
            Ct);
        await store.AppendAsync([Entry(rule, keys[0], RuleHistoryOutcome.Executed) with { Subject = new string('s', 500) }], Ct);

        var entries = await store.QueryAsync(new RuleHistoryQuery { Limit = RuleHistoryQuery.MaxLimit + 100 }, Ct);
        Assert.Equal(SqliteRuleStore.MaxHistoryEntries, entries.Count);
        Assert.DoesNotContain(entries, e => e.TimeUtc < _time.GetUtcNow() - SqliteRuleStore.HistoryRetention);
        Assert.Equal(RuleHistoryEntry.MaxSubjectLength, entries[0].Subject!.Length);
    }

    [Fact]
    public async Task Ledger_RecordsEachKeyOnce_AndSurvivesReopening()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        var key = new RuleLedgerKey(Guid.NewGuid(), "hash", keys[0], RuleActionKind.Flag, RuleLedgerDisposition.Attempted);

        Assert.False(await store.ContainsAsync(key, Ct));
        Assert.True(await store.TryRecordAsync(key, Ct));
        Assert.False(await store.TryRecordAsync(key, Ct));
        Assert.True(await store.TryRecordAsync(key with { Disposition = RuleLedgerDisposition.Skipped, Detail = "ReadOnlyAccount" }, Ct));
        Assert.True(await store.TryRecordAsync(key with { RuleContentHash = "other" }, Ct));

        cache.Dispose();
        _caches.Remove(cache);
        var (_, reopened) = await CreateAsync();
        Assert.True(await reopened.ContainsAsync(key, Ct));
        Assert.False(await reopened.TryRecordAsync(key, Ct));
    }

    [Fact]
    public async Task Ledger_StoresContentIdentities_WhichAreNotCachedMessages()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        // The format RuleProcessingService.ContentIdentity writes: U+0001 "content:" + SHA-256 hex.
        var identity = new MessageKey(keys[0].AccountId, "\u0001content:" + new string('a', 64));
        var key = new RuleLedgerKey(Guid.NewGuid(), "hash", identity, RuleActionKind.MoveToTrash, RuleLedgerDisposition.Attempted);

        Assert.True(await store.TryRecordAsync(key, Ct));
        Assert.True(await store.ContainsAsync(key, Ct));
        Assert.False(await store.TryRecordAsync(key, Ct));

        // Removed with the account's data like every other ledger row.
        await cache.DeleteAccountDataAsync(keys[0].AccountId, Ct);
        Assert.False(await store.ContainsAsync(key, Ct));
    }

    [Fact]
    public async Task DeletingAccountData_RemovesRuleData()
    {
        var (cache, store) = await CreateAsync();
        var keys = await AddMessagesAsync(cache, "m1");
        var ledgerKey = new RuleLedgerKey(Guid.NewGuid(), "hash", keys[0], RuleActionKind.Flag, RuleLedgerDisposition.Attempted);
        await store.SaveAsync([Annotation(keys[0], "h")], Ct);
        await store.AppendAsync([Entry(Guid.NewGuid(), keys[0], RuleHistoryOutcome.Executed)], Ct);
        await store.TryRecordAsync(ledgerKey, Ct);

        await cache.DeleteAccountDataAsync(_account, Ct);

        Assert.Null(await store.GetAsync(keys[0], Ct));
        Assert.Empty(await store.QueryAsync(new RuleHistoryQuery(), Ct));
        Assert.False(await store.ContainsAsync(ledgerKey, Ct));
    }

    [Fact]
    public async Task Version1Database_IsMigratedAdditively_KeepingMessagesAndCursors()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        await using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            var statements = new List<string> { CacheSchema.CreateVersionTable };
            statements.AddRange(CacheSchema.Migrations.Single(m => m.Version == 1).Statements);
            statements.Add("INSERT INTO schema_version (id, version) VALUES (1, 1);");
            statements.Add(
                "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, local_json) " +
                $"VALUES ('{_account}', 'legacy', 'Old subject', 1, 1, 1, '{{\"highlightColor\":\"#010203\"}}');");
            statements.Add($"INSERT INTO cursors (account_id, scope_id, cursor, updated_utc) VALUES ('{_account}', 'INBOX', 'cur', 1);");
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(Ct);
            }
        }

        var (cache, store) = await CreateAsync();

        Assert.Equal(CacheSchema.CurrentVersion, (await cache.GetStatisticsAsync(Ct)).SchemaVersion);
        Assert.Equal("cur", await cache.GetCursorAsync(_account, "INBOX", Ct));
        var key = new MessageKey(_account, "legacy");
        var legacy = await cache.GetAsync(key, Ct);
        Assert.Equal("Old subject", legacy!.Summary.Subject);

        // Without a rule annotation the old local state is still shown; an annotation then takes precedence.
        Assert.Equal("#010203", legacy.Local.HighlightColor);
        await store.SaveAsync([Annotation(key, "h") with { HighlightColor = "#FFFFFF" }], Ct);
        Assert.Equal("#FFFFFF", (await cache.GetAsync(key, Ct))!.Local.HighlightColor);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!, "cache.db.*-*"));
    }

    private async Task<(SqliteMailboxCache Cache, SqliteRuleStore Store)> CreateAsync()
    {
        var cache = new SqliteMailboxCache(DatabasePath, _time, NullLogger<SqliteMailboxCache>.Instance);
        _caches.Add(cache);
        await cache.InitializeAsync(Ct);
        return (cache, new SqliteRuleStore(cache, _time, NullLogger<SqliteRuleStore>.Instance));
    }

    private async Task<List<MessageKey>> AddMessagesAsync(SqliteMailboxCache cache, params string[] ids)
    {
        var summaries = ids.Select((id, index) => new MessageSummary
        {
            Key = new MessageKey(_account, id),
            Subject = "Subject",
            ReceivedUtc = _time.GetUtcNow().AddMinutes(index),
        }).ToArray();
        await cache.ApplySyncResultAsync(_account, "INBOX", new SyncResult { Kind = SyncResultKind.Incremental, Upserts = summaries, NextCursor = "c1" }, Ct);
        return [.. summaries.Select(s => s.Key)];
    }

    private RuleAnnotation Annotation(MessageKey key, string hash) => new()
    {
        Key = key,
        RuleSetHash = hash,
        EvaluatedUtc = _time.GetUtcNow(),
    };

    private RuleHistoryEntry Entry(Guid rule, MessageKey key, RuleHistoryOutcome outcome, string? reason = null) => new()
    {
        TimeUtc = _time.GetUtcNow(),
        RuleId = rule,
        RuleName = "Rule",
        Message = key,
        Action = RuleActionKind.MoveToTrash,
        Outcome = outcome,
        Reason = reason,
        Subject = "Subject",
    };
}
