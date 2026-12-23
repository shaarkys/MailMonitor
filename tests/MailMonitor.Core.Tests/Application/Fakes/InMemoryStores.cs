using MailMonitor.Core.Accounts;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;

namespace MailMonitor.Core.Tests.Application.Fakes;

/// <summary>Configuration store keeping the configuration in memory.</summary>
internal sealed class InMemoryConfigurationStore : IConfigurationStore
{
    private readonly Lock _gate = new();
    private AppConfiguration _configuration;

    public InMemoryConfigurationStore(AppConfiguration? configuration = null) => _configuration = configuration ?? new AppConfiguration();

    public int SaveCount { get; private set; }

    /// <summary>When set, <see cref="SaveAsync"/> throws it and saves nothing.</summary>
    public Exception? SaveFailure { get; set; }

    public AppConfiguration Current
    {
        get { lock (_gate) { return _configuration; } }
        set { lock (_gate) { _configuration = value; } }
    }

    public Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Current);
    }

    public async Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Yield so concurrent load-modify-save sequences would interleave without serialization.
        await Task.Yield();
        if (SaveFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            _configuration = configuration;
            SaveCount++;
        }
    }
}

/// <summary>Secret store keeping secrets in memory, with failure injection.</summary>
internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SecretReference, byte[]> _secrets = [];

    public bool FailDeletes { get; set; }

    public bool FailCreates { get; set; }

    public int Count
    {
        get { lock (_gate) { return _secrets.Count; } }
    }

    public bool Contains(SecretReference reference)
    {
        lock (_gate)
        {
            return _secrets.ContainsKey(reference);
        }
    }

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "memory", null));

    public Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        if (FailCreates)
        {
            throw new SecretStoreException("The vault is locked (simulated).");
        }

        var reference = SecretReference.New();
        lock (_gate)
        {
            _secrets[reference] = secret.ToArray();
        }

        return Task.FromResult(reference);
    }

    public Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _secrets[reference] = secret.ToArray();
        }

        return Task.CompletedTask;
    }

    public Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_secrets.TryGetValue(reference, out var value) ? value.ToArray() : null);
        }
    }

    public Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        if (FailDeletes)
        {
            throw new SecretStoreException("The vault is locked (simulated).");
        }

        lock (_gate)
        {
            _secrets.Remove(reference);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Recorded call of <see cref="IMailboxCache.RecordOperationStateAsync"/>.</summary>
internal sealed record OperationStateRecord(IReadOnlyList<MessageKey> Keys, MessageOperationKind Kind, OperationState State);

/// <summary>
/// Mailbox cache with the semantics documented on <see cref="IMailboxCache"/>: atomic apply,
/// CursorInvalid only clears the cursor, Partial never removes, CompleteSnapshot prunes the scope,
/// and a persistent notification ledger.
/// </summary>
internal sealed class InMemoryMailboxCache : IMailboxCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(AccountId, string), string> _cursors = [];
    private readonly Dictionary<MessageKey, (CachedMessage Message, string Scope)> _messages = [];
    private readonly HashSet<MessageKey> _notified = [];
    private readonly Dictionary<AccountId, AccountRuntimeStatus> _statuses = [];
    private readonly List<AccountRuntimeStatus> _statusHistory = [];
    private readonly List<OperationStateRecord> _operationRecords = [];
    private readonly List<(AccountId Account, string Scope, SyncResult Result)> _applied = [];
    private readonly List<AccountId> _deletedAccounts = [];

    public Func<AccountId, string, SyncResult, Exception?>? ApplyFailure { get; set; }

    public bool FailDeleteAccountData { get; set; }

    public IReadOnlyList<AccountRuntimeStatus> StatusHistory
    {
        get { lock (_gate) { return [.. _statusHistory]; } }
    }

    public IReadOnlyList<OperationStateRecord> OperationRecords
    {
        get { lock (_gate) { return [.. _operationRecords]; } }
    }

    public IReadOnlyList<(AccountId Account, string Scope, SyncResult Result)> Applied
    {
        get { lock (_gate) { return [.. _applied]; } }
    }

    public IReadOnlyList<AccountId> DeletedAccounts
    {
        get { lock (_gate) { return [.. _deletedAccounts]; } }
    }

    public int MessageCount
    {
        get { lock (_gate) { return _messages.Count; } }
    }

    public void SetCursor(AccountId accountId, string scopeId, string cursor)
    {
        lock (_gate)
        {
            _cursors[(accountId, scopeId)] = cursor;
        }
    }

    public string? PeekCursor(AccountId accountId, string scopeId)
    {
        lock (_gate)
        {
            return _cursors.TryGetValue((accountId, scopeId), out var cursor) ? cursor : null;
        }
    }

    public void AddMessage(MessageSummary summary, string scope = "inbox")
    {
        lock (_gate)
        {
            _messages[summary.Key] = (new CachedMessage(summary, new LocalMessageState()), scope);
        }
    }

    public void MarkAsNotified(MessageKey key)
    {
        lock (_gate)
        {
            _notified.Add(key);
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<string?> GetCursorAsync(AccountId accountId, string scopeId, CancellationToken cancellationToken) =>
        Task.FromResult(PeekCursor(accountId, scopeId));

    public Task<SyncApplyResult> ApplySyncResultAsync(AccountId accountId, string scopeId, SyncResult result, CancellationToken cancellationToken)
    {
        if (ApplyFailure?.Invoke(accountId, scopeId, result) is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            _applied.Add((accountId, scopeId, result));
            if (result.Kind == SyncResultKind.CursorInvalid)
            {
                _cursors.Remove((accountId, scopeId));
                return Task.FromResult(new SyncApplyResult([], 0, 0));
            }

            var discovered = new List<MessageKey>();
            var updated = 0;
            foreach (var summary in result.Upserts)
            {
                if (_messages.TryGetValue(summary.Key, out var existing))
                {
                    // Same semantics as the SQLite cache: a changed server read state drops the local override.
                    var local = existing.Message.Local;
                    if (existing.Message.Summary.IsRead != summary.IsRead)
                    {
                        local = local with { LocalRead = null };
                    }

                    var updatedMessage = new CachedMessage(summary, local);
                    if (updatedMessage.IsEffectivelyRead)
                    {
                        updatedMessage = updatedMessage with { Local = local with { IsNew = false } };
                    }

                    _messages[summary.Key] = (updatedMessage, scopeId);
                    updated++;
                }
                else
                {
                    _messages[summary.Key] = (new CachedMessage(summary, new LocalMessageState()), scopeId);
                    discovered.Add(summary.Key);
                }
            }

            var removed = 0;
            foreach (var key in result.Removed)
            {
                if (_messages.Remove(key))
                {
                    removed++;
                }
            }

            if (result.Kind == SyncResultKind.CompleteSnapshot && result.CompleteIdSet is { } complete)
            {
                var stale = _messages
                    .Where(m => m.Key.AccountId == accountId && m.Value.Scope == scopeId && !complete.Contains(m.Key.ProviderMessageId))
                    .Select(m => m.Key)
                    .ToList();
                foreach (var key in stale)
                {
                    _messages.Remove(key);
                    removed++;
                }
            }

            if (result.NextCursor is { } next)
            {
                _cursors[(accountId, scopeId)] = next;
            }
            else
            {
                _cursors.Remove((accountId, scopeId));
            }

            return Task.FromResult(new SyncApplyResult(discovered, updated, removed));
        }
    }

    public Task<IReadOnlyList<CachedMessage>> QueryAsync(MessageQuery query, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<CachedMessage> result = [.. _messages.Values
                .Select(v => v.Message)
                .Where(m => query.Accounts.Count == 0 || query.Accounts.Contains(m.Summary.Key.AccountId))
                .Where(m => (!query.UnreadOnly || !m.IsEffectivelyRead) && (!query.ReadMessagesOnly || m.IsEffectivelyRead) && (!query.NewOnly || m.Local.IsNew))
                .OrderByDescending(m => m.Summary.ReceivedUtc)
                .Skip(query.Offset)
                .Take(query.Limit)];
            return Task.FromResult(result);
        }
    }

    public async Task<int> CountAsync(MessageQuery query, CancellationToken cancellationToken) =>
        (await QueryAsync(query with { Offset = 0, Limit = int.MaxValue }, cancellationToken)).Count;

    public Task<CachedMessage?> GetAsync(MessageKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_messages.TryGetValue(key, out var value) ? value.Message : null);
        }
    }

    public Task SetLocalStateAsync(MessageKey key, LocalMessageState state, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_messages.TryGetValue(key, out var value))
            {
                // The mark for deletion is owned by SetMarkedForDeleteAsync (contract), so it is kept here.
                _messages[key] = (value.Message with { Local = state with { MarkedForDelete = value.Message.Local.MarkedForDelete } }, value.Scope);
            }
        }

        return Task.CompletedTask;
    }

    public Task RecordOperationStateAsync(IReadOnlyList<MessageKey> keys, MessageOperationKind kind, OperationState state, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _operationRecords.Add(new OperationStateRecord([.. keys], kind, state));
            foreach (var key in keys)
            {
                if (_messages.TryGetValue(key, out var value))
                {
                    _messages[key] = (value.Message with { Local = value.Message.Local with { LastOperationKind = kind, LastOperationState = state } }, value.Scope);
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> SetLocalReadAsync(IReadOnlyList<MessageKey> keys, bool? read, CancellationToken cancellationToken) =>
        Task.FromResult(Update(keys, m =>
        {
            var local = m.Local with { LocalRead = read };
            var changed = m with { Local = local };
            return changed.IsEffectivelyRead ? changed with { Local = local with { IsNew = false } } : changed;
        }));

    public Task<int> MarkNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken) =>
        Task.FromResult(Update(keys, m => m.IsEffectivelyRead || m.Local.IsNew ? null : m with { Local = m.Local with { IsNew = true } }));

    public Task<int> ClearNewAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken) =>
        Task.FromResult(Update(keys, m => m.Local.IsNew ? m with { Local = m.Local with { IsNew = false } } : null));

    public Task<int> SetMarkedForDeleteAsync(IReadOnlyList<MessageKey> keys, bool marked, CancellationToken cancellationToken) =>
        Task.FromResult(Update(keys, m => m.Local.MarkedForDelete == marked ? null : m with { Local = m.Local with { MarkedForDelete = marked } }));

    public Task<IReadOnlyList<MessageKey>> GetMarkedForDeleteAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MessageKey> keys = [.. _messages.Values
                .Select(v => v.Message)
                .Where(m => m.Local.MarkedForDelete)
                .OrderBy(m => m.Summary.Key.AccountId.ToString(), StringComparer.Ordinal)
                .ThenByDescending(m => m.Summary.ReceivedUtc)
                .Select(m => m.Summary.Key)];
            return Task.FromResult(keys);
        }
    }

    public Task<int> ClearAllNewAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return ClearNewAsync([.. _messages.Keys], cancellationToken);
        }
    }

    /// <summary>Applies <paramref name="change"/> (null = unchanged) to the known keys; returns the number changed.</summary>
    private int Update(IReadOnlyList<MessageKey> keys, Func<CachedMessage, CachedMessage?> change)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var key in keys.Distinct())
            {
                if (_messages.TryGetValue(key, out var value) && change(value.Message) is { } changed)
                {
                    _messages[key] = (changed, value.Scope);
                    count++;
                }
            }

            return count;
        }
    }

    public Task<IReadOnlyList<MessageKey>> MarkNotifiedAsync(IReadOnlyList<MessageKey> keys, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MessageKey> fresh = [.. keys.Where(_notified.Add)];
            return Task.FromResult(fresh);
        }
    }

    public Task<AccountRuntimeStatus?> GetStatusAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_statuses.TryGetValue(accountId, out var status) ? status : null);
        }
    }

    public Task SetStatusAsync(AccountRuntimeStatus status, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _statuses[status.AccountId] = status;
            _statusHistory.Add(status);
        }

        return Task.CompletedTask;
    }

    public Task<int> RetainScopesAsync(AccountId accountId, IReadOnlyCollection<string> scopeIds, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var retained = scopeIds.ToHashSet(StringComparer.Ordinal);
            var stale = _messages.Where(m => m.Key.AccountId == accountId && !retained.Contains(m.Value.Scope)).Select(m => m.Key).ToList();
            foreach (var key in stale)
            {
                _messages.Remove(key);
            }

            foreach (var cursorKey in _cursors.Keys.Where(k => k.Item1 == accountId && !retained.Contains(k.Item2)).ToList())
            {
                _cursors.Remove(cursorKey);
            }

            return Task.FromResult(stale.Count);
        }
    }

    public Task DeleteAccountDataAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        if (FailDeleteAccountData)
        {
            throw new IOException("The cache database is locked (simulated).");
        }

        lock (_gate)
        {
            _deletedAccounts.Add(accountId);
            foreach (var key in _messages.Keys.Where(k => k.AccountId == accountId).ToList())
            {
                _messages.Remove(key);
            }

            foreach (var cursorKey in _cursors.Keys.Where(k => k.Item1 == accountId).ToList())
            {
                _cursors.Remove(cursorKey);
            }

            _statuses.Remove(accountId);
        }

        return Task.CompletedTask;
    }

    public Task<int> CleanupAsync(TimeSpan retention, CancellationToken cancellationToken) => Task.FromResult(0);

    public Task<CacheStatistics> GetStatisticsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new CacheStatistics(MessageCount, 0, 1, "in-memory"));
}
