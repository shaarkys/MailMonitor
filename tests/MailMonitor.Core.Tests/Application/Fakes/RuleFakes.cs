using System.Text;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Rules;
using MailMonitor.Core.Storage;

namespace MailMonitor.Core.Tests.Application.Fakes;

/// <summary>In-memory annotation store, history and ledger (same contracts as the SQLite store).</summary>
internal sealed class InMemoryRuleStore(IMailboxCache cache) : IRuleAnnotationStore, IRuleHistoryStore, IRuleActionLedger
{
    private readonly Lock _gate = new();
    private readonly Dictionary<MessageKey, RuleAnnotation> _annotations = [];
    private readonly List<RuleHistoryEntry> _history = [];
    private readonly HashSet<RuleLedgerKey> _ledger = [];
    private long _nextId = 1;

    public int SaveCalls { get; private set; }

    public IReadOnlyList<RuleHistoryEntry> History
    {
        get { lock (_gate) { return [.. _history]; } }
    }

    public IReadOnlyCollection<RuleLedgerKey> Ledger
    {
        get { lock (_gate) { return [.. _ledger]; } }
    }

    public RuleAnnotation? Peek(MessageKey key)
    {
        lock (_gate)
        {
            return _annotations.TryGetValue(key, out var annotation) ? annotation : null;
        }
    }

    public Task<RuleAnnotation?> GetAsync(MessageKey key, CancellationToken cancellationToken) => Task.FromResult(Peek(key));

    public Task<IReadOnlyDictionary<MessageKey, RuleAnnotation>> GetManyAsync(IReadOnlyCollection<MessageKey> keys, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyDictionary<MessageKey, RuleAnnotation> result = keys
                .Distinct()
                .Where(_annotations.ContainsKey)
                .ToDictionary(k => k, k => _annotations[k]);
            return Task.FromResult(result);
        }
    }

    public async Task SaveAsync(IReadOnlyList<RuleAnnotation> annotations, CancellationToken cancellationToken)
    {
        foreach (var annotation in annotations)
        {
            if (await cache.GetAsync(annotation.Key, cancellationToken) is null)
            {
                continue;
            }

            lock (_gate)
            {
                _annotations[annotation.Key] = annotation;
            }
        }

        lock (_gate)
        {
            SaveCalls++;
        }
    }

    public async Task<IReadOnlyList<MessageKey>> GetStaleKeysAsync(string ruleSetHash, AccountId? accountId, int limit, CancellationToken cancellationToken)
    {
        var messages = await cache.QueryAsync(
            new MessageQuery { Accounts = accountId is { } id ? [id] : [], Limit = int.MaxValue },
            cancellationToken);
        lock (_gate)
        {
            return [.. messages
                .Select(m => m.Summary.Key)
                .Where(k => !_annotations.TryGetValue(k, out var a) || a.RuleSetHash != ruleSetHash)
                .Take(limit)];
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _annotations.Clear();
        }

        return Task.CompletedTask;
    }

    public Task AppendAsync(IReadOnlyList<RuleHistoryEntry> entries, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            foreach (var entry in entries)
            {
                _history.Add(entry with { Id = _nextId++ });
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RuleHistoryEntry>> QueryAsync(RuleHistoryQuery query, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<RuleHistoryEntry> result = [.. _history
                .Where(e => query.RuleId is null || e.RuleId == query.RuleId)
                .Where(e => query.AccountId is null || e.Message.AccountId == query.AccountId)
                .OrderByDescending(e => e.Id)
                .Take(query.Limit)];
            return Task.FromResult(result);
        }
    }

    public Task ClearAsync(Guid? ruleId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _history.RemoveAll(e => ruleId is null || e.RuleId == ruleId);
        }

        return Task.CompletedTask;
    }

    public Task<bool> ContainsAsync(RuleLedgerKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_ledger.Contains(key));
        }
    }

    public Task<bool> TryRecordAsync(RuleLedgerKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_ledger.Add(key));
        }
    }
}

/// <summary>Extractor that reads the raw bytes as UTF-8 text after the first blank line (enough for synthetic messages).</summary>
internal sealed class FakeBodyExtractor : IMessageBodyTextExtractor
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public async Task<string?> ExtractPlainTextAsync(Stream rawMessage, int maxChars, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        using var reader = new StreamReader(rawMessage, Encoding.UTF8, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var body = separator >= 0 ? text[(separator + 4)..] : text;
        return body.Length <= maxChars ? body : body[..maxChars];
    }
}
