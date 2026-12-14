using System.Text.Json;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;
using MailMonitor.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Rules;

/// <summary>
/// SQLite implementation of the rule annotation store, the rule execution history and the executed-action ledger. The
/// tables live in the message cache database (schema version 2, <see cref="CacheSchema"/>), so they are migrated,
/// moved aside and rebuilt together with the cache. Every value is bound as a parameter. Message bodies are never stored;
/// history subjects are truncated (<see cref="RuleHistoryEntry.MaxSubjectLength"/>).
/// </summary>
public sealed partial class SqliteRuleStore : IRuleAnnotationStore, IRuleHistoryStore, IRuleActionLedger
{
    /// <summary>History entries kept at most (oldest are deleted first).</summary>
    public const int MaxHistoryEntries = 5000;

    /// <summary>History entries older than this are deleted.</summary>
    public static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Ledger entries older than this are deleted. Long enough that a message cannot be re-processed while it is still
    /// cached (the cache keeps removed messages for at most its retention period, 30 days by default).
    /// </summary>
    public static readonly TimeSpan LedgerRetention = TimeSpan.FromDays(400);

    /// <summary>Ledger entries kept at most; beyond it the oldest are deleted.</summary>
    public const int MaxLedgerEntries = 200_000;

    private const int MaxStoredTextLength = 4096;

    private readonly SqliteMailboxCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<SqliteRuleStore> _logger;

    public SqliteRuleStore(SqliteMailboxCache cache, TimeProvider timeProvider, ILogger<SqliteRuleStore> logger)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _cache = cache;
        _time = timeProvider;
        _logger = logger;
    }

    public async Task<RuleAnnotation?> GetAsync(MessageKey key, CancellationToken cancellationToken)
    {
        var result = await GetManyAsync([key], cancellationToken).ConfigureAwait(false);
        return result.TryGetValue(key, out var annotation) ? annotation : null;
    }

    public async Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>> GetManyAsync(
        IReadOnlyCollection<MessageKey> keys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var result = new Dictionary<MessageKey, RuleAnnotation>();
        if (keys.Count == 0)
        {
            return result;
        }

        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            foreach (var key in keys.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT rule_set_hash, highlight_color, categories_json, matched_rule_ids_json, matched_rule_names_json, " +
                    "suppress_notification, sound_requested, sound_name, evaluated_utc FROM rule_annotations " +
                    "WHERE account_id = $account AND provider_id = $provider;";
                command.Parameters.AddWithValue("$account", key.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", key.ProviderMessageId ?? string.Empty);
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        result[key] = ReadAnnotation(key, reader);
                    }
                }
            }
        }

        return result;
    }

    public async Task SaveAsync(IReadOnlyList<RuleAnnotation> annotations, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(annotations);
        if (annotations.Count == 0)
        {
            return;
        }

        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var annotation in annotations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(annotation, nameof(annotations));
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;

                // INSERT ... SELECT only writes annotations of cached messages (the foreign key would reject the others).
                command.CommandText =
                    "INSERT INTO rule_annotations (account_id, provider_id, rule_set_hash, highlight_color, categories_json, " +
                    "matched_rule_ids_json, matched_rule_names_json, suppress_notification, sound_requested, sound_name, evaluated_utc) " +
                    "SELECT $account, $provider, $hash, $highlight, $categories, $ids, $names, $suppress, $sound, $soundName, $evaluated " +
                    "WHERE EXISTS (SELECT 1 FROM messages WHERE account_id = $account AND provider_id = $provider) " +
                    "ON CONFLICT (account_id, provider_id) DO UPDATE SET rule_set_hash = excluded.rule_set_hash, " +
                    "highlight_color = excluded.highlight_color, categories_json = excluded.categories_json, " +
                    "matched_rule_ids_json = excluded.matched_rule_ids_json, matched_rule_names_json = excluded.matched_rule_names_json, " +
                    "suppress_notification = excluded.suppress_notification, sound_requested = excluded.sound_requested, " +
                    "sound_name = excluded.sound_name, evaluated_utc = excluded.evaluated_utc;";
                command.Parameters.AddWithValue("$account", annotation.Key.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", annotation.Key.ProviderMessageId ?? string.Empty);
                command.Parameters.AddWithValue("$hash", annotation.RuleSetHash ?? string.Empty);
                command.Parameters.AddWithValue("$highlight", (object?)Truncate(annotation.HighlightColor, 16) ?? DBNull.Value);
                command.Parameters.AddWithValue("$categories", ToJson(annotation.Categories.Take(RuleAnnotation.MaxCategories)));
                command.Parameters.AddWithValue("$ids", ToJson(annotation.MatchedRuleIds.Take(RuleAnnotation.MaxMatchedRules).Select(id => id.ToString("D"))));
                command.Parameters.AddWithValue("$names", ToJson(annotation.MatchedRuleNames.Take(RuleAnnotation.MaxMatchedRules)));
                command.Parameters.AddWithValue("$suppress", annotation.SuppressNotification ? 1 : 0);
                command.Parameters.AddWithValue("$sound", annotation.SoundRequested ? 1 : 0);
                command.Parameters.AddWithValue("$soundName", (object?)Truncate(annotation.SoundName, 64) ?? DBNull.Value);
                command.Parameters.AddWithValue("$evaluated", annotation.EvaluatedUtc.ToUnixTimeMilliseconds());
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
    }

    public async Task<IReadOnlyList<MessageKey>> GetStaleKeysAsync(string ruleSetHash, AccountId? accountId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ruleSetHash);
        limit = Math.Clamp(limit, 0, 10_000);
        if (limit == 0)
        {
            return [];
        }

        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT m.account_id, m.provider_id FROM messages m " +
                "LEFT JOIN rule_annotations ra ON ra.account_id = m.account_id AND ra.provider_id = m.provider_id " +
                "WHERE m.removed_utc IS NULL AND (ra.rule_set_hash IS NULL OR ra.rule_set_hash <> $hash) " +
                (accountId is null ? string.Empty : "AND m.account_id = $account ") +
                "ORDER BY m.received_utc DESC, m.account_id, m.provider_id LIMIT $limit;";
            command.Parameters.AddWithValue("$hash", ruleSetHash);
            command.Parameters.AddWithValue("$limit", limit);
            if (accountId is { } id)
            {
                command.Parameters.AddWithValue("$account", id.ToString());
            }

            var keys = new List<MessageKey>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (AccountId.TryParse(reader.GetString(0), out var parsed))
                    {
                        keys.Add(new MessageKey(parsed, reader.GetString(1)));
                    }
                }
            }

            return keys;
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM rule_annotations;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task AppendAsync(IReadOnlyList<RuleHistoryEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var entry in entries.Take(MaxHistoryEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(entry, nameof(entries));
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "INSERT INTO rule_history (time_utc, rule_id, rule_name, account_id, provider_id, action, action_argument, outcome, reason, subject) " +
                    "VALUES ($time, $rule, $name, $account, $provider, $action, $argument, $outcome, $reason, $subject);";
                command.Parameters.AddWithValue("$time", entry.TimeUtc.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$rule", entry.RuleId.ToString("D"));
                command.Parameters.AddWithValue("$name", Truncate(entry.RuleName, RuleHistoryEntry.MaxRuleNameLength) ?? string.Empty);
                command.Parameters.AddWithValue("$account", entry.Message.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", Truncate(entry.Message.ProviderMessageId, MaxStoredTextLength) ?? string.Empty);
                command.Parameters.AddWithValue("$action", (int)entry.Action);
                command.Parameters.AddWithValue("$argument", (object?)Truncate(entry.ActionArgument, RuleHistoryEntry.MaxReasonLength) ?? DBNull.Value);
                command.Parameters.AddWithValue("$outcome", (int)entry.Outcome);
                command.Parameters.AddWithValue("$reason", (object?)Truncate(entry.Reason, RuleHistoryEntry.MaxReasonLength) ?? DBNull.Value);
                command.Parameters.AddWithValue("$subject", (object?)Truncate(entry.Subject, RuleHistoryEntry.MaxSubjectLength) ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await PruneAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
    }

    public async Task<IReadOnlyList<RuleHistoryEntry>> QueryAsync(RuleHistoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 0, RuleHistoryQuery.MaxLimit);
        if (limit == 0)
        {
            return [];
        }

        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            var filters = new List<string>();
            if (query.RuleId is { } ruleId)
            {
                filters.Add("rule_id = $rule");
                command.Parameters.AddWithValue("$rule", ruleId.ToString("D"));
            }

            if (query.AccountId is { } accountId)
            {
                filters.Add("account_id = $account");
                command.Parameters.AddWithValue("$account", accountId.ToString());
            }

            command.CommandText =
                "SELECT id, time_utc, rule_id, rule_name, account_id, provider_id, action, action_argument, outcome, reason, subject " +
                "FROM rule_history" + (filters.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", filters)) +
                " ORDER BY id DESC LIMIT $limit;";
            command.Parameters.AddWithValue("$limit", limit);

            var entries = new List<RuleHistoryEntry>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!Guid.TryParse(reader.GetString(2), out var rule) || !AccountId.TryParse(reader.GetString(4), out var account)
                        || !Enum.IsDefined((RuleActionKind)reader.GetInt32(6)) || !Enum.IsDefined((RuleHistoryOutcome)reader.GetInt32(8)))
                    {
                        LogInvalidHistoryRow(_logger);
                        continue;
                    }

                    entries.Add(new RuleHistoryEntry
                    {
                        Id = reader.GetInt64(0),
                        TimeUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                        RuleId = rule,
                        RuleName = reader.GetString(3),
                        Message = new MessageKey(account, reader.GetString(5)),
                        Action = (RuleActionKind)reader.GetInt32(6),
                        ActionArgument = reader.IsDBNull(7) ? null : reader.GetString(7),
                        Outcome = (RuleHistoryOutcome)reader.GetInt32(8),
                        Reason = reader.IsDBNull(9) ? null : reader.GetString(9),
                        Subject = reader.IsDBNull(10) ? null : reader.GetString(10),
                    });
                }
            }

            return entries;
        }
    }

    public async Task ClearAsync(Guid? ruleId, CancellationToken cancellationToken)
    {
        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            if (ruleId is { } id)
            {
                command.CommandText = "DELETE FROM rule_history WHERE rule_id = $rule;";
                command.Parameters.AddWithValue("$rule", id.ToString("D"));
            }
            else
            {
                command.CommandText = "DELETE FROM rule_history;";
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> TryRecordAsync(RuleLedgerKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key.RuleContentHash);
        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO rule_action_ledger (rule_id, rule_hash, account_id, provider_id, action, disposition, detail, recorded_utc) " +
                "VALUES ($rule, $hash, $account, $provider, $action, $disposition, $detail, $now) ON CONFLICT DO NOTHING;";
            AddLedgerParameters(command, key);
            command.Parameters.AddWithValue("$now", _time.GetUtcNow().ToUnixTimeMilliseconds());
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
    }

    public async Task<bool> ContainsAsync(RuleLedgerKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key.RuleContentHash);
        var connection = await _cache.OpenSharedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT 1 FROM rule_action_ledger WHERE rule_id = $rule AND rule_hash = $hash AND account_id = $account " +
                "AND provider_id = $provider AND action = $action AND disposition = $disposition AND detail = $detail;";
            AddLedgerParameters(command, key);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
    }

    private static void AddLedgerParameters(SqliteCommand command, RuleLedgerKey key)
    {
        command.Parameters.AddWithValue("$rule", key.RuleId.ToString("D"));
        command.Parameters.AddWithValue("$hash", key.RuleContentHash);
        command.Parameters.AddWithValue("$account", key.Message.AccountId.ToString());
        command.Parameters.AddWithValue("$provider", key.Message.ProviderMessageId ?? string.Empty);
        command.Parameters.AddWithValue("$action", (int)key.Action);
        command.Parameters.AddWithValue("$disposition", (int)key.Disposition);
        command.Parameters.AddWithValue("$detail", Truncate(key.Detail, RuleHistoryEntry.MaxReasonLength) ?? string.Empty);
    }

    /// <summary>Applies history and ledger retention (count and age).</summary>
    private static async Task PruneAsync(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var (sql, value) in new (string Sql, long Value)[]
        {
            ("DELETE FROM rule_history WHERE time_utc < $value;", (now - HistoryRetention).ToUnixTimeMilliseconds()),
            ("DELETE FROM rule_history WHERE id <= (SELECT id FROM rule_history ORDER BY id DESC LIMIT 1 OFFSET $value);", MaxHistoryEntries),
            ("DELETE FROM rule_action_ledger WHERE recorded_utc < $value;", (now - LedgerRetention).ToUnixTimeMilliseconds()),
            ("DELETE FROM rule_action_ledger WHERE rowid IN (SELECT rowid FROM rule_action_ledger ORDER BY recorded_utc DESC LIMIT -1 OFFSET $value);", MaxLedgerEntries),
        })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private RuleAnnotation ReadAnnotation(MessageKey key, SqliteDataReader reader) => new()
    {
        Key = key,
        RuleSetHash = reader.GetString(0),
        HighlightColor = reader.IsDBNull(1) ? null : reader.GetString(1),
        Categories = FromJson(reader, 2),
        MatchedRuleIds = [.. FromJson(reader, 3).Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)],
        MatchedRuleNames = FromJson(reader, 4),
        SuppressNotification = reader.GetInt64(5) != 0,
        SoundRequested = reader.GetInt64(6) != 0,
        SoundName = reader.IsDBNull(7) ? null : reader.GetString(7),
        EvaluatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
    };

    private string[] FromJson(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(reader.GetString(ordinal), CacheJsonContext.Default.StringArray) ?? [];
        }
        catch (JsonException)
        {
            LogInvalidAnnotationRow(_logger);
            return [];
        }
    }

    private static string ToJson(IEnumerable<string> values) =>
        JsonSerializer.Serialize(values.Select(v => Truncate(v, MaxStoredTextLength) ?? string.Empty).ToArray(), CacheJsonContext.Default.StringArray);

    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        var cut = value[..maxLength];
        return char.IsHighSurrogate(cut[^1]) ? cut[..^1] : cut;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped an unreadable rule history row.")]
    private static partial void LogInvalidHistoryRow(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped an unreadable rule annotation value.")]
    private static partial void LogInvalidAnnotationRow(ILogger logger);
}
