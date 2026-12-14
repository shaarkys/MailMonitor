using MailMonitor.Core.Messages;

namespace MailMonitor.Application.Rules;

/// <summary>
/// Small in-memory LRU of extracted plain-text bodies fetched for rules, so re-evaluations (changed messages,
/// recomputation after a rule edit, dry runs) do not download the same message again. Bounded by entry count and total
/// characters; never persisted (message content is not written to disk for rules).
/// </summary>
internal sealed class RuleBodyCache
{
    private readonly int _maxEntries;
    private readonly long _maxTotalChars;
    private readonly Lock _gate = new();
    private readonly Dictionary<MessageKey, LinkedListNode<(MessageKey Key, string Text)>> _index = [];
    private readonly LinkedList<(MessageKey Key, string Text)> _order = new();
    private long _totalChars;

    public RuleBodyCache(int maxEntries = 64, long maxTotalChars = 2 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalChars, 1);
        _maxEntries = maxEntries;
        _maxTotalChars = maxTotalChars;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _index.Count;
            }
        }
    }

    public string? TryGet(MessageKey key)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var node))
            {
                return null;
            }

            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Text;
        }
    }

    public void Add(MessageKey key, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > _maxTotalChars)
        {
            return;
        }

        lock (_gate)
        {
            if (_index.Remove(key, out var existing))
            {
                _order.Remove(existing);
                _totalChars -= existing.Value.Text.Length;
            }

            _index[key] = _order.AddFirst((key, text));
            _totalChars += text.Length;
            while (_index.Count > _maxEntries || _totalChars > _maxTotalChars)
            {
                var last = _order.Last!;
                _order.RemoveLast();
                _index.Remove(last.Value.Key);
                _totalChars -= last.Value.Text.Length;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _index.Clear();
            _order.Clear();
            _totalChars = 0;
        }
    }
}
