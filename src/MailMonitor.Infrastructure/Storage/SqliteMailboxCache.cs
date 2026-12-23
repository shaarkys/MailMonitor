using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Infrastructure.Paths;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Infrastructure.Storage;

/// <summary>
/// <see cref="IMailboxCache"/> backed by a local SQLite database (WAL journal). Every member opens
/// its own pooled connection, so the cache is safe for concurrent use. Values are always bound as
/// parameters; timestamps are stored as UTC Unix milliseconds. The cache is non-authoritative: a
/// corrupt database or one written by a newer schema is moved aside and rebuilt from the server.
/// </summary>
public sealed partial class SqliteMailboxCache : IMailboxCache, IDisposable
{
    /// <summary>Hard upper bound of rows returned by one query.</summary>
    public const int MaxQueryLimit = 10_000;

    /// <summary>Upper bound of a stored error text.</summary>
    public const int MaxErrorLength = 2_000;

    // The notification ledger outlives cached rows so a message deleted and re-listed by a
    // misbehaving server within this window never notifies twice.
    private static readonly TimeSpan MinimumNotifiedRetention = TimeSpan.FromDays(90);

    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    private const string Pragmas =
        "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA secure_delete = ON;";

    private const string MessageColumns =
        "m.account_id, m.provider_id, m.subject, m.from_name, m.from_address, m.to_json, m.received_utc, m.size_bytes, " +
        "m.size_approx, m.is_read, m.is_flagged, m.has_attachments, m.internet_message_id, m.headers_json, " +
        "m.folder_ids_json, m.first_seen_utc, m.local_json, m.last_op_kind, m.last_op_state, " +
        "ra.rule_set_hash, ra.highlight_color, ra.categories_json, ra.matched_rule_names_json, m.local_read, m.is_new, m.marked_for_delete";

    // The read state the user sees (schema v3): the local override, else the server state; unknown counts as unread.
    private const string EffectiveRead = "COALESCE(m.local_read, m.is_read, 0)";

    // Rule annotations (schema v2) supply the local highlight/categories/matched rules when present.
    private const string MessageSource =
        " FROM messages m LEFT JOIN rule_annotations ra ON ra.account_id = m.account_id AND ra.provider_id = m.provider_id";

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SqliteMailboxCache> _logger;
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private volatile bool _initialized;

    public SqliteMailboxCache(string databasePath, TimeProvider timeProvider, ILogger<SqliteMailboxCache> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _databasePath = Path.GetFullPath(databasePath);
        _timeProvider = timeProvider;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                AppPaths.CreatePrivateDirectory(directory);
            }

            var outcome = await OpenAndMigrateAsync(cancellationToken).ConfigureAwait(false);
            if (outcome.Status != OpenStatus.Ready)
            {
                var reason = outcome.Status == OpenStatus.Newer
                    ? string.Create(CultureInfo.InvariantCulture, $"newer-v{outcome.FoundVersion}")
                    : "corrupt";
                var movedTo = MoveDatabaseAside(reason);
                LogDatabaseMovedAside(_logger, reason, Path.GetFileName(movedTo));

                outcome = await OpenAndMigrateAsync(cancellationToken).ConfigureAwait(false);
                if (outcome.Status != OpenStatus.Ready)
                {
                    throw new InvalidOperationException("The message cache could not be recreated.");
                }
            }

            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    public async Task<string?> GetCursorAsync(AccountId accountId, string scopeId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(scopeId);
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null,
                "SELECT cursor FROM cursors WHERE account_id = $account AND scope_id = $scope;");
            command.Parameters.AddWithValue("$account", accountId.ToString());
            command.Parameters.AddWithValue("$scope", scopeId);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
    }

    public async Task<SyncApplyResult> ApplySyncResultAsync(
        AccountId accountId,
        string scopeId,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(scopeId);
        ArgumentNullException.ThrowIfNull(result);
        ValidateSyncResult(accountId, result);

        var account = accountId.ToString();
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();

            if (result.Kind == SyncResultKind.CursorInvalid)
            {
                await DeleteCursorAsync(connection, transaction, account, scopeId, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                LogCursorInvalidated(_logger, account, scopeId);
                return new SyncApplyResult([], 0, 0);
            }

            var now = NowMilliseconds();
            var newlyDiscovered = new List<MessageKey>();
            var updated = 0;
            foreach (var summary in result.Upserts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var inserted = await UpsertMessageAsync(connection, transaction, account, summary, now, cancellationToken).ConfigureAwait(false);
                await AddScopeMembershipAsync(connection, transaction, account, scopeId, summary.Key.ProviderMessageId, cancellationToken)
                    .ConfigureAwait(false);
                if (inserted)
                {
                    newlyDiscovered.Add(summary.Key);
                }
                else
                {
                    updated++;
                }
            }

            var removed = 0;
            switch (result.Kind)
            {
                case SyncResultKind.Incremental:
                    foreach (var key in result.Removed)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        removed += await RemoveFromScopeAsync(connection, transaction, account, scopeId, key.ProviderMessageId, now, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    break;

                case SyncResultKind.CompleteSnapshot:
                    removed += await PruneScopeAsync(connection, transaction, account, scopeId, result, now, cancellationToken)
                        .ConfigureAwait(false);
                    break;

                case SyncResultKind.Partial:
                    // A partial listing never implies deletion, not even for explicitly reported keys.
                    if (result.Removed.Count > 0)
                    {
                        LogPartialRemovalsIgnored(_logger, result.Removed.Count);
                    }

                    break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (result.NextCursor is null)
            {
                await DeleteCursorAsync(connection, transaction, account, scopeId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using var cursorCommand = CreateCommand(connection, transaction,
                    "INSERT INTO cursors (account_id, scope_id, cursor, updated_utc) VALUES ($account, $scope, $cursor, $now) " +
                    "ON CONFLICT (account_id, scope_id) DO UPDATE SET cursor = excluded.cursor, updated_utc = excluded.updated_utc;");
                cursorCommand.Parameters.AddWithValue("$account", account);
                cursorCommand.Parameters.AddWithValue("$scope", scopeId);
                cursorCommand.Parameters.AddWithValue("$cursor", result.NextCursor);
                cursorCommand.Parameters.AddWithValue("$now", now);
                await cursorCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            LogSyncApplied(_logger, account, scopeId, result.Kind, newlyDiscovered.Count, updated, removed);
            return new SyncApplyResult(newlyDiscovered, updated, removed);
        }
    }

    public async Task<IReadOnlyList<CachedMessage>> QueryAsync(MessageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 0, MaxQueryLimit);
        if (limit == 0)
        {
            return [];
        }

        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            var sql = new StringBuilder("SELECT ").Append(MessageColumns).Append(MessageSource);
            AppendFilters(sql, command, query);
            var direction = query.Descending ? " DESC" : " ASC";
            sql.Append(" ORDER BY ").Append(SortExpression(query.SortBy)).Append(direction)
                .Append(", m.account_id").Append(direction)
                .Append(", m.provider_id").Append(direction)
                .Append(" LIMIT $limit OFFSET $offset;");
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", Math.Max(0, query.Offset));
            SetCommandText(command, sql);

            var messages = new List<CachedMessage>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (ReadMessage(reader) is { } message)
                    {
                        messages.Add(message);
                    }
                }
            }

            return messages;
        }
    }

    public async Task<int> CountAsync(MessageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            var sql = new StringBuilder("SELECT COUNT(*) FROM messages m");
            AppendFilters(sql, command, query);
            sql.Append(';');
            SetCommandText(command, sql);
            var count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return Convert.ToInt32(count, CultureInfo.InvariantCulture);
        }
    }

    public async Task<CachedMessage?> GetAsync(MessageKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key.ProviderMessageId);
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null,
                "SELECT " + MessageColumns + MessageSource + " " +
                "WHERE m.account_id = $account AND m.provider_id = $provider AND m.removed_utc IS NULL;");
            command.Parameters.AddWithValue("$account", key.AccountId.ToString());
            command.Parameters.AddWithValue("$provider", key.ProviderMessageId);
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadMessage(reader) : null;
            }
        }
    }

    public async Task SetLocalStateAsync(MessageKey key, LocalMessageState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key.ProviderMessageId);
        ArgumentNullException.ThrowIfNull(state);

        var stored = new StoredLocalState(
            state.HighlightColor,
            state.Categories.Count > 0 ? [.. state.Categories] : null,
            state.MatchedRules.Count > 0 ? [.. state.MatchedRules] : null);
        var json = JsonSerializer.Serialize(stored, CacheJsonContext.Default.StoredLocalState);

        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            // First-seen time is owned by the cache and is therefore not overwritten here.
            await using var command = CreateCommand(connection, null,
                "UPDATE messages SET local_json = $local, last_op_kind = $kind, last_op_state = $state " +
                "WHERE account_id = $account AND provider_id = $provider;");
            command.Parameters.AddWithValue("$local", json);
            command.Parameters.AddWithValue("$kind", ToDb((int?)state.LastOperationKind));
            command.Parameters.AddWithValue("$state", ToDb((int?)state.LastOperationState));
            command.Parameters.AddWithValue("$account", key.AccountId.ToString());
            command.Parameters.AddWithValue("$provider", key.ProviderMessageId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                LogUnknownMessage(_logger, nameof(SetLocalStateAsync));
            }
        }
    }

    public async Task RecordOperationStateAsync(
        IReadOnlyList<MessageKey> keys,
        MessageOperationKind kind,
        OperationState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return;
        }

        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var command = CreateCommand(connection, transaction,
                    "UPDATE messages SET last_op_kind = $kind, last_op_state = $state " +
                    "WHERE account_id = $account AND provider_id = $provider;");
                command.Parameters.AddWithValue("$kind", (int)kind);
                command.Parameters.AddWithValue("$state", (int)state);
                command.Parameters.AddWithValue("$account", key.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", key.ProviderMessageId ?? string.Empty);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
        }
    }

    public Task<int> SetLocalReadAsync(IReadOnlyList<MessageKey> keys, bool? read, CancellationToken cancellationToken) =>
        UpdateMessagesAsync(
            keys,
            "UPDATE messages SET local_read = $read, is_new = CASE WHEN COALESCE($read, is_read, 0) = 1 THEN 0 ELSE is_new END " +
            "WHERE account_id = $account AND provider_id = $provider;",
            parameters => parameters.AddWithValue("$read", ToDb(read)),
            cancellationToken);

    /// <summary>
    /// A row of the same account with the same Internet Message-ID, first seen before this one: the same message under an
    /// earlier provider key (an IMAP message moved to another monitored folder, or also present in another folder).
    /// </summary>
    private const string EarlierSiblingCondition =
        "o.account_id = messages.account_id AND o.internet_message_id = messages.internet_message_id " +
        "AND o.provider_id <> messages.provider_id AND o.first_seen_utc < messages.first_seen_utc";

    public async Task<int> MarkNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        // A message known before under another key keeps its local read state (unless the server read state differs: the
        // server wins, as in the upsert) and is not new mail.
        await UpdateMessagesAsync(
            keys,
            "UPDATE messages SET local_read = (SELECT o.local_read FROM messages o WHERE " + EarlierSiblingCondition + " " +
            "AND o.local_read IS NOT NULL AND o.is_read IS messages.is_read ORDER BY o.last_seen_utc DESC LIMIT 1) " +
            "WHERE account_id = $account AND provider_id = $provider AND local_read IS NULL " +
            "AND internet_message_id IS NOT NULL AND internet_message_id <> '' " +
            "AND EXISTS (SELECT 1 FROM messages o WHERE " + EarlierSiblingCondition + " AND o.local_read IS NOT NULL AND o.is_read IS messages.is_read);",
            null,
            cancellationToken).ConfigureAwait(false);

        return await UpdateMessagesAsync(
            keys,
            "UPDATE messages SET is_new = 1 WHERE account_id = $account AND provider_id = $provider AND is_new = 0 " +
            "AND removed_utc IS NULL AND COALESCE(local_read, is_read, 0) = 0 " +
            "AND (internet_message_id IS NULL OR internet_message_id = '' " +
            "OR NOT EXISTS (SELECT 1 FROM messages o WHERE " + EarlierSiblingCondition + "));",
            null,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<int> ClearNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken) =>
        UpdateMessagesAsync(
            keys,
            "UPDATE messages SET is_new = 0 WHERE account_id = $account AND provider_id = $provider AND is_new = 1;",
            null,
            cancellationToken);

    public Task<int> SetMarkedForDeleteAsync(IReadOnlyList<MessageKey> keys, bool marked, CancellationToken cancellationToken) =>
        UpdateMessagesAsync(
            keys,
            "UPDATE messages SET marked_for_delete = $marked WHERE account_id = $account AND provider_id = $provider " +
            "AND removed_utc IS NULL AND marked_for_delete <> $marked;",
            parameters => parameters.AddWithValue("$marked", marked ? 1 : 0),
            cancellationToken);

    public async Task<IReadOnlyList<MessageKey>> GetMarkedForDeleteAsync(CancellationToken cancellationToken)
    {
        var keys = new List<MessageKey>();
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null,
                "SELECT account_id, provider_id FROM messages WHERE marked_for_delete = 1 AND removed_utc IS NULL " +
                "ORDER BY account_id, received_utc DESC, provider_id;");
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (AccountId.TryParse(reader.GetString(0), out var accountId))
                    {
                        keys.Add(new MessageKey(accountId, reader.GetString(1)));
                    }
                    else
                    {
                        LogInvalidRow(_logger, "account_id");
                    }
                }
            }
        }

        return keys;
    }

    public async Task<int> ClearAllNewAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null, "UPDATE messages SET is_new = 0 WHERE is_new = 1;");
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one keyed UPDATE per message in a single transaction; returns the number of rows changed.</summary>
    private async Task<int> UpdateMessagesAsync(
        IReadOnlyList<MessageKey> keys,
        string sql,
        Action<SqliteParameterCollection>? addParameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return 0;
        }

        var changed = 0;
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var key in keys.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrEmpty(key.ProviderMessageId, nameof(keys));
                await using var command = CreateCommand(connection, transaction, sql);
                addParameters?.Invoke(command.Parameters);
                command.Parameters.AddWithValue("$account", key.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", key.ProviderMessageId);
                changed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        return changed;
    }

    public async Task<IReadOnlyList<MessageKey>> MarkNotifiedAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return [];
        }

        var now = NowMilliseconds();
        var inserted = new List<MessageKey>();
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrEmpty(key.ProviderMessageId, nameof(keys));
                await using var command = CreateCommand(connection, transaction,
                    "INSERT OR IGNORE INTO notified (account_id, provider_id, notified_utc) VALUES ($account, $provider, $now);");
                command.Parameters.AddWithValue("$account", key.AccountId.ToString());
                command.Parameters.AddWithValue("$provider", key.ProviderMessageId);
                command.Parameters.AddWithValue("$now", now);
                if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    inserted.Add(key);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        return inserted;
    }

    public async Task<AccountRuntimeStatus?> GetStatusAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null,
                "SELECT state, authentication, last_attempt_utc, last_success_utc, next_scheduled_utc, last_error, consecutive_failures " +
                "FROM account_status WHERE account_id = $account;");
            command.Parameters.AddWithValue("$account", accountId.ToString());
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                return new AccountRuntimeStatus
                {
                    AccountId = accountId,
                    State = ToEnum(reader.GetInt32(0), AccountConnectionState.Unknown),
                    Authentication = ToEnum(reader.GetInt32(1), AuthenticationStatus.Unknown),
                    LastAttemptUtc = ReadTimestamp(reader, 2),
                    LastSuccessUtc = ReadTimestamp(reader, 3),
                    NextScheduledUtc = ReadTimestamp(reader, 4),
                    LastError = reader.IsDBNull(5) ? null : reader.GetString(5),
                    ConsecutiveFailures = reader.GetInt32(6),
                };
            }
        }
    }

    public async Task SetStatusAsync(AccountRuntimeStatus status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(status);
        var error = status.LastError is { Length: > MaxErrorLength } longError ? longError[..MaxErrorLength] : status.LastError;

        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var command = CreateCommand(connection, null,
                "INSERT INTO account_status (account_id, state, authentication, last_attempt_utc, last_success_utc, next_scheduled_utc, " +
                "last_error, consecutive_failures, updated_utc) VALUES ($account, $state, $auth, $attempt, $success, $next, $error, $failures, $now) " +
                "ON CONFLICT (account_id) DO UPDATE SET state = excluded.state, authentication = excluded.authentication, " +
                "last_attempt_utc = excluded.last_attempt_utc, last_success_utc = excluded.last_success_utc, " +
                "next_scheduled_utc = excluded.next_scheduled_utc, last_error = excluded.last_error, " +
                "consecutive_failures = excluded.consecutive_failures, updated_utc = excluded.updated_utc;");
            command.Parameters.AddWithValue("$account", status.AccountId.ToString());
            command.Parameters.AddWithValue("$state", (int)status.State);
            command.Parameters.AddWithValue("$auth", (int)status.Authentication);
            command.Parameters.AddWithValue("$attempt", ToDb(status.LastAttemptUtc?.ToUnixTimeMilliseconds()));
            command.Parameters.AddWithValue("$success", ToDb(status.LastSuccessUtc?.ToUnixTimeMilliseconds()));
            command.Parameters.AddWithValue("$next", ToDb(status.NextScheduledUtc?.ToUnixTimeMilliseconds()));
            command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            command.Parameters.AddWithValue("$failures", status.ConsecutiveFailures);
            command.Parameters.AddWithValue("$now", NowMilliseconds());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> RetainScopesAsync(AccountId accountId, IReadOnlyCollection<string> scopeIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopeIds);
        var retained = new HashSet<string>(scopeIds.Where(s => !string.IsNullOrEmpty(s)), StringComparer.Ordinal);
        var account = accountId.ToString();
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            var stale = new HashSet<string>(StringComparer.Ordinal);
            await using (var select = CreateCommand(connection, transaction,
                "SELECT DISTINCT scope_id FROM message_scopes WHERE account_id = $account " +
                "UNION SELECT scope_id FROM cursors WHERE account_id = $account;"))
            {
                select.Parameters.AddWithValue("$account", account);
                var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var scope = reader.GetString(0);
                        if (!retained.Contains(scope))
                        {
                            stale.Add(scope);
                        }
                    }
                }
            }

            if (stale.Count == 0)
            {
                return 0;
            }

            foreach (var scope in stale)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var sql in new[]
                {
                    "DELETE FROM message_scopes WHERE account_id = $account AND scope_id = $scope;",
                    "DELETE FROM cursors WHERE account_id = $account AND scope_id = $scope;",
                })
                {
                    await using var command = CreateCommand(connection, transaction, sql);
                    command.Parameters.AddWithValue("$account", account);
                    command.Parameters.AddWithValue("$scope", scope);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            int removed;
            await using (var softRemove = CreateCommand(connection, transaction,
                "UPDATE messages SET removed_utc = $now, marked_for_delete = 0 WHERE account_id = $account AND removed_utc IS NULL " +
                "AND NOT EXISTS (SELECT 1 FROM message_scopes s WHERE s.account_id = messages.account_id AND s.provider_id = messages.provider_id);"))
            {
                softRemove.Parameters.AddWithValue("$now", NowMilliseconds());
                softRemove.Parameters.AddWithValue("$account", account);
                removed = await softRemove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            LogScopesRetired(_logger, account, stale.Count, removed);
            return removed;
        }
    }

    public async Task DeleteAccountDataAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var account = accountId.ToString();
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var transaction = connection.BeginTransaction();
            foreach (var sql in new[]
            {
                "DELETE FROM message_scopes WHERE account_id = $account;",
                "DELETE FROM messages WHERE account_id = $account;",
                "DELETE FROM cursors WHERE account_id = $account;",
                "DELETE FROM notified WHERE account_id = $account;",
                "DELETE FROM account_status WHERE account_id = $account;",
                "DELETE FROM rule_annotations WHERE account_id = $account;",
                "DELETE FROM rule_history WHERE account_id = $account;",
                "DELETE FROM rule_action_ledger WHERE account_id = $account;",
            })
            {
                await using var command = CreateCommand(connection, transaction, sql);
                command.Parameters.AddWithValue("$account", account);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        LogAccountDataDeleted(_logger, account);
    }

    public Task<int> CleanupAsync(TimeSpan retention, CancellationToken cancellationToken) =>
        CleanupAsync(retention, vacuum: false, cancellationToken);

    /// <summary>
    /// Hard-deletes messages soft-removed before <paramref name="retention"/> ago and notification
    /// ledger entries older than max(retention, 90 days) whose message no longer exists. With
    /// <paramref name="vacuum"/> the file is compacted afterwards (outside the transaction).
    /// </summary>
    public async Task<int> CleanupAsync(TimeSpan retention, bool vacuum, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);

        var now = _timeProvider.GetUtcNow();
        var messageCutoff = now - retention;
        var ledgerCutoff = now - (retention > MinimumNotifiedRetention ? retention : MinimumNotifiedRetention);

        int deleted;
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using (var transaction = connection.BeginTransaction())
            {
                await using var messages = CreateCommand(connection, transaction,
                    "DELETE FROM messages WHERE removed_utc IS NOT NULL AND removed_utc < $cutoff;");
                messages.Parameters.AddWithValue("$cutoff", messageCutoff.ToUnixTimeMilliseconds());
                deleted = await messages.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var ledger = CreateCommand(connection, transaction,
                    "DELETE FROM notified WHERE notified_utc < $cutoff AND NOT EXISTS " +
                    "(SELECT 1 FROM messages m WHERE m.account_id = notified.account_id AND m.provider_id = notified.provider_id);");
                ledger.Parameters.AddWithValue("$cutoff", ledgerCutoff.ToUnixTimeMilliseconds());
                deleted += await ledger.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }

            if (vacuum)
            {
                await using var command = CreateCommand(connection, null, "VACUUM;");
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        LogCleanup(_logger, deleted, vacuum);
        return deleted;
    }

    public async Task<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await using var count = CreateCommand(connection, null, "SELECT COUNT(*) FROM messages WHERE removed_utc IS NULL;");
            var messageCount = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);

            await using var versionCommand = CreateCommand(connection, null, "SELECT sqlite_version();");
            var sqliteVersion = (string?)await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? string.Empty;

            var schemaVersion = await ReadSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            var size = File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0;
            return new CacheStatistics(messageCount, size, schemaVersion, sqliteVersion);
        }
    }

    /// <summary>Releases pooled connections so the database file is no longer held open.</summary>
    public void Dispose()
    {
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        _initializationGate.Dispose();
    }

    private static void ValidateSyncResult(AccountId accountId, SyncResult result)
    {
        foreach (var summary in result.Upserts)
        {
            ArgumentNullException.ThrowIfNull(summary, nameof(result));
            if (summary.Key.AccountId != accountId)
            {
                throw new ArgumentException("A synchronization result contains a message of another account.", nameof(result));
            }

            ArgumentNullException.ThrowIfNull(summary.Key.ProviderMessageId, nameof(result));
        }

        foreach (var key in result.Removed)
        {
            if (key.AccountId != accountId)
            {
                throw new ArgumentException("A synchronization result removes a message of another account.", nameof(result));
            }

            ArgumentNullException.ThrowIfNull(key.ProviderMessageId, nameof(result));
        }

        if (result.Kind == SyncResultKind.CompleteSnapshot && result.CompleteIdSet is null)
        {
            throw new ArgumentException("A complete snapshot must carry the complete identifier set.", nameof(result));
        }
    }

    private static async Task<bool> UpsertMessageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string account,
        MessageSummary summary,
        long now,
        CancellationToken cancellationToken)
    {
        bool exists;
        await using (var select = CreateCommand(connection, transaction,
            "SELECT 1 FROM messages WHERE account_id = $account AND provider_id = $provider;"))
        {
            select.Parameters.AddWithValue("$account", account);
            select.Parameters.AddWithValue("$provider", summary.Key.ProviderMessageId);
            exists = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
        }

        // Re-appearing (soft-removed) rows are updated, not re-inserted, so they keep their local
        // state and first-seen time and are not reported as newly discovered. When the server reports a different read
        // state than stored (another client read or unread the message, or it became known), the local read override is
        // dropped: the server wins. A message that is effectively read afterwards is no longer new. SET expressions see
        // the old row values.
        var sql = exists
            ? "UPDATE messages SET subject = $subject, from_name = $fromName, from_address = $fromAddress, to_json = $to, " +
              "local_read = CASE WHEN is_read IS $isRead THEN local_read ELSE NULL END, " +
              "is_new = CASE WHEN COALESCE(CASE WHEN is_read IS $isRead THEN local_read ELSE NULL END, $isRead, 0) = 1 THEN 0 ELSE is_new END, " +
              "received_utc = $received, size_bytes = $size, size_approx = $sizeApprox, is_read = $isRead, is_flagged = $isFlagged, " +
              "has_attachments = $hasAttachments, internet_message_id = $messageId, headers_json = $headers, folder_ids_json = $folders, " +
              "search_text = $search, last_seen_utc = $now, removed_utc = NULL WHERE account_id = $account AND provider_id = $provider;"
            : "INSERT INTO messages (account_id, provider_id, subject, from_name, from_address, to_json, received_utc, size_bytes, " +
              "size_approx, is_read, is_flagged, has_attachments, internet_message_id, headers_json, folder_ids_json, search_text, " +
              "first_seen_utc, last_seen_utc) VALUES ($account, $provider, $subject, $fromName, $fromAddress, $to, $received, $size, " +
              "$sizeApprox, $isRead, $isFlagged, $hasAttachments, $messageId, $headers, $folders, $search, $now, $now);";

        await using var command = CreateCommand(connection, transaction, sql);
        var parameters = command.Parameters;
        parameters.AddWithValue("$account", account);
        parameters.AddWithValue("$provider", summary.Key.ProviderMessageId);
        parameters.AddWithValue("$subject", summary.Subject ?? string.Empty);
        parameters.AddWithValue("$fromName", (object?)summary.From?.DisplayName ?? DBNull.Value);
        parameters.AddWithValue("$fromAddress", (object?)summary.From?.Address ?? DBNull.Value);
        parameters.AddWithValue("$to", SerializeAddresses(summary.To));
        parameters.AddWithValue("$received", summary.ReceivedUtc.ToUnixTimeMilliseconds());
        parameters.AddWithValue("$size", ToDb(summary.SizeBytes));
        parameters.AddWithValue("$sizeApprox", summary.SizeIsApproximate ? 1 : 0);
        parameters.AddWithValue("$isRead", ToDb(summary.IsRead));
        parameters.AddWithValue("$isFlagged", ToDb(summary.IsFlagged));
        parameters.AddWithValue("$hasAttachments", ToDb(summary.HasAttachments));
        parameters.AddWithValue("$messageId", (object?)summary.InternetMessageId ?? DBNull.Value);
        parameters.AddWithValue("$headers", SerializeHeaders(summary.Headers));
        parameters.AddWithValue("$folders", JsonSerializer.Serialize(summary.FolderIds?.ToArray() ?? [], CacheJsonContext.Default.StringArray));
        parameters.AddWithValue("$search", BuildSearchText(summary));
        parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return !exists;
    }

    private static async Task AddScopeMembershipAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string account,
        string scopeId,
        string providerId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction,
            "INSERT OR IGNORE INTO message_scopes (account_id, scope_id, provider_id) VALUES ($account, $scope, $provider);");
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$scope", scopeId);
        command.Parameters.AddWithValue("$provider", providerId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the scope membership and soft-removes the message when no scope contains it any more.</summary>
    private static async Task<int> RemoveFromScopeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string account,
        string scopeId,
        string providerId,
        long now,
        CancellationToken cancellationToken)
    {
        await using (var delete = CreateCommand(connection, transaction,
            "DELETE FROM message_scopes WHERE account_id = $account AND scope_id = $scope AND provider_id = $provider;"))
        {
            delete.Parameters.AddWithValue("$account", account);
            delete.Parameters.AddWithValue("$scope", scopeId);
            delete.Parameters.AddWithValue("$provider", providerId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var softRemove = CreateCommand(connection, transaction,
            "UPDATE messages SET removed_utc = $now, marked_for_delete = 0 WHERE account_id = $account AND provider_id = $provider AND removed_utc IS NULL " +
            "AND NOT EXISTS (SELECT 1 FROM message_scopes s WHERE s.account_id = messages.account_id AND s.provider_id = messages.provider_id);");
        softRemove.Parameters.AddWithValue("$now", now);
        softRemove.Parameters.AddWithValue("$account", account);
        softRemove.Parameters.AddWithValue("$provider", providerId);
        return await softRemove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> PruneScopeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string account,
        string scopeId,
        SyncResult result,
        long now,
        CancellationToken cancellationToken)
    {
        var members = new List<string>();
        await using (var select = CreateCommand(connection, transaction,
            "SELECT provider_id FROM message_scopes WHERE account_id = $account AND scope_id = $scope;"))
        {
            select.Parameters.AddWithValue("$account", account);
            select.Parameters.AddWithValue("$scope", scopeId);
            var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    members.Add(reader.GetString(0));
                }
            }
        }

        var present = new HashSet<string>(result.CompleteIdSet!, StringComparer.Ordinal);
        foreach (var summary in result.Upserts)
        {
            present.Add(summary.Key.ProviderMessageId);
        }

        var removed = 0;
        foreach (var providerId in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!present.Contains(providerId))
            {
                removed += await RemoveFromScopeAsync(connection, transaction, account, scopeId, providerId, now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return removed;
    }

    private static async Task DeleteCursorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string account,
        string scopeId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction,
            "DELETE FROM cursors WHERE account_id = $account AND scope_id = $scope;");
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$scope", scopeId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AppendFilters(StringBuilder sql, SqliteCommand command, MessageQuery query)
    {
        sql.Append(" WHERE m.removed_utc IS NULL");

        var accounts = query.Accounts.Distinct().ToArray();
        if (accounts.Length > 0)
        {
            sql.Append(" AND m.account_id IN (");
            for (var i = 0; i < accounts.Length; i++)
            {
                var name = "$account" + i.ToString(CultureInfo.InvariantCulture);
                sql.Append(i == 0 ? string.Empty : ", ").Append(name);
                command.Parameters.AddWithValue(name, accounts[i].ToString());
            }

            sql.Append(')');
        }

        if (!string.IsNullOrEmpty(query.FolderId))
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM message_scopes s WHERE s.account_id = m.account_id ")
                .Append("AND s.provider_id = m.provider_id AND s.scope_id = $folder)");
            command.Parameters.AddWithValue("$folder", query.FolderId);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            sql.Append(" AND m.search_text LIKE $search ESCAPE '\\'");
            command.Parameters.AddWithValue("$search", "%" + EscapeLike(query.SearchText.Trim().ToLowerInvariant()) + "%");
        }

        if (query.UnreadOnly)
        {
            // An unknown read state (POP3) without a local override counts as unread.
            sql.Append(" AND ").Append(EffectiveRead).Append(" = 0");
        }

        if (query.ReadMessagesOnly)
        {
            sql.Append(" AND ").Append(EffectiveRead).Append(" = 1");
        }

        if (query.NewOnly)
        {
            sql.Append(" AND m.is_new = 1");
        }

        if (query.FlaggedOnly)
        {
            sql.Append(" AND m.is_flagged = 1");
        }
    }

    private static string SortExpression(MessageSortField field) => field switch
    {
        MessageSortField.Sender => "m.from_address COLLATE NOCASE",
        MessageSortField.Subject => "m.subject COLLATE NOCASE",
        MessageSortField.Size => "m.size_bytes",
        MessageSortField.Account => "m.account_id",
        _ => "m.received_utc",
    };

    // The text is assembled only from constant fragments and generated parameter names; every value
    // is bound as a parameter.
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Command text consists of constant fragments and generated parameter names only.")]
    private static void SetCommandText(SqliteCommand command, StringBuilder sql) => command.CommandText = sql.ToString();

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string BuildSearchText(MessageSummary summary) =>
        string.Join('\n', summary.Subject ?? string.Empty, summary.From?.DisplayName ?? string.Empty, summary.From?.Address ?? string.Empty)
            .ToLowerInvariant();

    private CachedMessage? ReadMessage(SqliteDataReader reader)
    {
        if (!AccountId.TryParse(reader.GetString(0), out var accountId))
        {
            LogInvalidRow(_logger, "account_id");
            return null;
        }

        var fromName = reader.IsDBNull(3) ? null : reader.GetString(3);
        var fromAddress = reader.IsDBNull(4) ? null : reader.GetString(4);
        var summary = new MessageSummary
        {
            Key = new MessageKey(accountId, reader.GetString(1)),
            Subject = reader.GetString(2),
            From = fromName is null && fromAddress is null ? null : new MailAddress(fromName, fromAddress ?? string.Empty),
            To = DeserializeOrDefault(reader.GetString(5), CacheJsonContext.Default.StoredAddressArray, [])
                .Select(a => new MailAddress(a.Name, a.Address ?? string.Empty))
                .ToArray(),
            ReceivedUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            SizeBytes = reader.IsDBNull(7) ? null : reader.GetInt64(7),
            SizeIsApproximate = reader.GetInt64(8) != 0,
            IsRead = ReadBoolean(reader, 9),
            IsFlagged = ReadBoolean(reader, 10),
            HasAttachments = ReadBoolean(reader, 11),
            InternetMessageId = reader.IsDBNull(12) ? null : reader.GetString(12),
            Headers = DeserializeHeaders(reader.GetString(13)),
            FolderIds = DeserializeOrDefault(reader.GetString(14), CacheJsonContext.Default.StringArray, []),
        };

        var stored = reader.IsDBNull(16)
            ? null
            : DeserializeOrDefault<StoredLocalState?>(reader.GetString(16), CacheJsonContext.Default.StoredLocalState!, null);
        var hasRuleAnnotation = !reader.IsDBNull(19);
        var local = new LocalMessageState
        {
            HighlightColor = hasRuleAnnotation ? (reader.IsDBNull(20) ? null : reader.GetString(20)) : stored?.HighlightColor,
            Categories = hasRuleAnnotation
                ? (reader.IsDBNull(21) ? [] : DeserializeOrDefault(reader.GetString(21), CacheJsonContext.Default.StringArray, []))
                : stored?.Categories ?? [],
            MatchedRules = hasRuleAnnotation
                ? (reader.IsDBNull(22) ? [] : DeserializeOrDefault(reader.GetString(22), CacheJsonContext.Default.StringArray, []))
                : stored?.MatchedRules ?? [],
            FirstSeenUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(15)),
            LastOperationKind = reader.IsDBNull(17) ? null : ToDefinedEnum<MessageOperationKind>(reader.GetInt32(17)),
            LastOperationState = reader.IsDBNull(18) ? null : ToDefinedEnum<OperationState>(reader.GetInt32(18)),
            LocalRead = ReadBoolean(reader, 23),
            IsNew = reader.GetInt64(24) != 0,
            MarkedForDelete = reader.GetInt64(25) != 0,
        };

        return new CachedMessage(summary, local);
    }

    private T DeserializeOrDefault<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, T fallback)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo) ?? fallback;
        }
        catch (JsonException)
        {
            LogInvalidRow(_logger, typeInfo.Type.Name);
            return fallback;
        }
    }

    private Dictionary<string, IReadOnlyList<string>> DeserializeHeaders(string json)
    {
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var stored = DeserializeOrDefault(json, CacheJsonContext.Default.DictionaryStringStringArray, []);
        foreach (var (name, values) in stored)
        {
            headers[name] = headers.TryGetValue(name, out var existing) ? [.. existing, .. values ?? []] : values ?? [];
        }

        return headers;
    }

    private static string SerializeAddresses(IReadOnlyList<MailAddress>? addresses) =>
        JsonSerializer.Serialize(
            (addresses ?? []).Select(a => new StoredAddress(a.DisplayName, a.Address)).ToArray(),
            CacheJsonContext.Default.StoredAddressArray);

    private static string SerializeHeaders(IReadOnlyDictionary<string, IReadOnlyList<string>>? headers)
    {
        var stored = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (headers is not null)
        {
            foreach (var (name, values) in headers)
            {
                stored[name] = values?.ToArray() ?? [];
            }
        }

        return JsonSerializer.Serialize(stored, CacheJsonContext.Default.DictionaryStringStringArray);
    }

    private static object ToDb(bool? value) => value is { } b ? (b ? 1 : 0) : DBNull.Value;

    private static object ToDb(long? value) => value is { } v ? v : DBNull.Value;

    private static object ToDb(int? value) => value is { } v ? v : DBNull.Value;

    private static bool? ReadBoolean(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;

    private static DateTimeOffset? ReadTimestamp(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal));

    private static TEnum ToEnum<TEnum>(int value, TEnum fallback)
        where TEnum : struct, Enum =>
        ToDefinedEnum<TEnum>(value) ?? fallback;

    private static TEnum? ToDefinedEnum<TEnum>(int value)
        where TEnum : struct, Enum
    {
        var candidate = (TEnum)Enum.ToObject(typeof(TEnum), value);
        return Enum.IsDefined(candidate) ? candidate : null;
    }

    private long NowMilliseconds() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Callers pass constant SQL; values are bound as parameters.")]
    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    /// <summary>
    /// Opens a pooled connection to the initialized (migrated) cache database with the cache's pragmas. Used by stores
    /// that keep their tables in the same database (rule annotations, history, ledger). The caller disposes it.
    /// </summary>
    internal Task<SqliteConnection> OpenSharedConnectionAsync(CancellationToken cancellationToken) => OpenAsync(cancellationToken);

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        return await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, null, Pragmas);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<OpenOutcome> OpenAndMigrateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                await using (var check = CreateCommand(connection, null, "PRAGMA quick_check;"))
                {
                    var checkResult = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                    if (!string.Equals(checkResult, "ok", StringComparison.Ordinal))
                    {
                        LogIntegrityCheckFailed(_logger);
                        return new OpenOutcome(OpenStatus.Corrupt, 0);
                    }
                }

                await using (var create = CreateCommand(connection, null, CacheSchema.CreateVersionTable))
                {
                    await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var version = await ReadSchemaVersionAsync(connection, cancellationToken).ConfigureAwait(false);
                if (version > CacheSchema.CurrentVersion)
                {
                    LogNewerSchema(_logger, version, CacheSchema.CurrentVersion);
                    return new OpenOutcome(OpenStatus.Newer, version);
                }

                foreach (var (targetVersion, statements) in CacheSchema.Migrations.Where(m => m.Version > version))
                {
                    using var transaction = connection.BeginTransaction();
                    foreach (var statement in statements)
                    {
                        await using var command = CreateCommand(connection, transaction, statement);
                        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await using (var setVersion = CreateCommand(connection, transaction,
                        "INSERT INTO schema_version (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;"))
                    {
                        setVersion.Parameters.AddWithValue("$version", targetVersion);
                        await setVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    transaction.Commit();
                    LogSchemaMigrated(_logger, targetVersion);
                }

                return new OpenOutcome(OpenStatus.Ready, CacheSchema.CurrentVersion);
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            LogDatabaseUnreadable(_logger, ex.SqliteErrorCode);
            return new OpenOutcome(OpenStatus.Corrupt, 0);
        }
    }

    private static async Task<int> ReadSchemaVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, null, "SELECT version FROM schema_version WHERE id = 1;");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>Closes pooled connections and renames the database and its WAL/SHM files.</summary>
    private string MoveDatabaseAside(string reason)
    {
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        var timestamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var target = $"{_databasePath}.{reason}-{timestamp}";
        for (var counter = 1; File.Exists(target); counter++)
        {
            target = string.Create(CultureInfo.InvariantCulture, $"{_databasePath}.{reason}-{timestamp}-{counter}");
        }

        foreach (var suffix in new[] { "-wal", "-shm", string.Empty })
        {
            var source = _databasePath + suffix;
            if (File.Exists(source))
            {
                File.Move(source, target + suffix);
            }
        }

        return target;
    }

    private enum OpenStatus
    {
        Ready = 0,
        Corrupt = 1,
        Newer = 2,
    }

    private readonly record struct OpenOutcome(OpenStatus Status, int FoundVersion);

    [LoggerMessage(EventId = 2000, Level = LogLevel.Information, Message = "Message cache schema migrated to version {Version}.")]
    private static partial void LogSchemaMigrated(ILogger logger, int version);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning, Message = "The message cache was created by schema version {FoundVersion}, newer than the supported version {SupportedVersion}.")]
    private static partial void LogNewerSchema(ILogger logger, int foundVersion, int supportedVersion);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "The message cache failed its integrity check.")]
    private static partial void LogIntegrityCheckFailed(ILogger logger);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Error, Message = "The message cache file is unreadable (SQLite error {ErrorCode}).")]
    private static partial void LogDatabaseUnreadable(ILogger logger, int errorCode);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Warning, Message = "The message cache ({Reason}) was moved aside as {FileName}; a new cache is created and filled by the next synchronization.")]
    private static partial void LogDatabaseMovedAside(ILogger logger, string reason, string fileName);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Debug, Message = "Applied {Kind} sync result for account {AccountId}, scope {ScopeId}: {New} new, {Updated} updated, {Removed} removed.")]
    private static partial void LogSyncApplied(ILogger logger, string accountId, string scopeId, SyncResultKind kind, int @new, int updated, int removed);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Information, Message = "Sync cursor of account {AccountId}, scope {ScopeId} was invalidated; a full resynchronization follows.")]
    private static partial void LogCursorInvalidated(ILogger logger, string accountId, string scopeId);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Warning, Message = "Ignored {Count} removal(s) reported in a partial sync result.")]
    private static partial void LogPartialRemovalsIgnored(ILogger logger, int count);

    [LoggerMessage(EventId = 2008, Level = LogLevel.Debug, Message = "{Operation} ignored an unknown message.")]
    private static partial void LogUnknownMessage(ILogger logger, string operation);

    [LoggerMessage(EventId = 2009, Level = LogLevel.Information, Message = "Deleted all cached data of account {AccountId}.")]
    private static partial void LogAccountDataDeleted(ILogger logger, string accountId);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Information, Message = "Cache cleanup deleted {Count} row(s) (vacuum: {Vacuum}).")]
    private static partial void LogCleanup(ILogger logger, int count, bool vacuum);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Warning, Message = "Skipped an unreadable cached value ({Item}).")]
    private static partial void LogInvalidRow(ILogger logger, string item);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Information, Message = "Retired {Scopes} unmonitored scope(s) of account {AccountId}; {Removed} message(s) removed from the cache.")]
    private static partial void LogScopesRetired(ILogger logger, string accountId, int scopes, int removed);
}
