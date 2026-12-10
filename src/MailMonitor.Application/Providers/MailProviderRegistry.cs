using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Providers;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Providers;

/// <summary>
/// Owns exactly one live <see cref="IMailProvider"/> per account. Providers are created lazily by
/// the first factory that supports the account's protocol and handed out as leases. Each instance
/// remembers the connection-relevant settings it was created from: a caller passing different
/// connection settings (for example a stale UI snapshot racing a settings change) gets a provider
/// built from the settings it passed, never a provider for another server or user. A replaced or
/// released instance is retired and disposed only after its last lease is disposed, so a caller
/// still working with it (a sync cycle, an operation, a preview download) is never broken.
/// </summary>
public sealed partial class MailProviderRegistry : IMailProviderRegistry, IAsyncDisposable
{
    private readonly IReadOnlyList<IMailProviderFactory> _factories;
    private readonly ILogger<MailProviderRegistry> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<AccountId, Entry> _providers = [];
    private bool _disposed;

    public MailProviderRegistry(IEnumerable<IMailProviderFactory> factories, ILogger<MailProviderRegistry> logger)
    {
        ArgumentNullException.ThrowIfNull(factories);
        ArgumentNullException.ThrowIfNull(logger);
        _factories = [.. factories];
        _logger = logger;
    }

    /// <inheritdoc />
    public MailProviderLease AcquireProvider(AccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);

        Entry? retiredUnused = null;
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_providers.TryGetValue(account.Id, out var existing)
                && AccountConnectionSettings.AreEquivalent(existing.Settings, account))
            {
                entry = existing;
            }
            else
            {
                var factory = _factories.FirstOrDefault(f => f.Supports(account.Protocol))
                    ?? throw new MailProviderException(
                        ProviderErrorCategory.Configuration,
                        $"No mail provider is available for protocol {account.Protocol}.");

                // Creation must not connect (providers connect lazily), so holding the lock is cheap and
                // guarantees that concurrent callers never create two instances for one account.
                var provider = factory.Create(account);
                if (existing is not null)
                {
                    // Replace the outdated instance. Callers may still hold leases on it; it is disposed
                    // after the last one is returned.
                    LogProviderReplaced(_logger, account.Id);
                    if (Retire(existing))
                    {
                        retiredUnused = existing;
                    }
                }

                entry = new Entry(account.Id, account, provider);
                _providers[account.Id] = entry;
                LogProviderCreated(_logger, account.Id, account.Protocol);
            }

            entry.Leases++;
        }

        if (retiredUnused is not null)
        {
            // Not awaited: the caller only wants the new instance; a failing close is logged.
            _ = Task.Run(() => DisposeProviderAsync(retiredUnused));
        }

        return new MailProviderLease(entry.Provider, () => ReturnLease(entry));
    }

    public async Task ReleaseAsync(AccountId accountId)
    {
        Entry? entry;
        bool unused;
        lock (_gate)
        {
            if (!_providers.Remove(accountId, out entry))
            {
                return;
            }

            unused = Retire(entry);
        }

        if (unused)
        {
            await DisposeProviderAsync(entry).ConfigureAwait(false);
        }
        else
        {
            LogProviderDisposalDeferred(_logger, accountId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> unused = [];
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _providers.Values)
            {
                if (Retire(entry))
                {
                    unused.Add(entry);
                }
            }

            _providers.Clear();
        }

        foreach (var entry in unused)
        {
            await DisposeProviderAsync(entry).ConfigureAwait(false);
        }
    }

    /// <summary>Marks the entry retired (caller holds the lock); returns whether it has no open lease left.</summary>
    private static bool Retire(Entry entry)
    {
        entry.Retired = true;
        return entry.Leases == 0;
    }

    private void ReturnLease(Entry entry)
    {
        bool dispose;
        lock (_gate)
        {
            entry.Leases--;
            dispose = entry.Retired && entry.Leases == 0;
        }

        if (dispose)
        {
            // The lease is disposed synchronously (often on the UI thread); close the connection in the background.
            _ = Task.Run(() => DisposeProviderAsync(entry));
        }
    }

    /// <summary>A provider instance and its lease count; <see cref="Leases"/> and <see cref="Retired"/> are guarded by the registry lock.</summary>
    private sealed class Entry(AccountId accountId, AccountSettings settings, IMailProvider provider)
    {
        public AccountId AccountId { get; } = accountId;

        public AccountSettings Settings { get; } = settings;

        public IMailProvider Provider { get; } = provider;

        public int Leases { get; set; }

        public bool Retired { get; set; }
    }

    private async Task DisposeProviderAsync(Entry entry)
    {
        try
        {
            await entry.Provider.DisposeAsync().ConfigureAwait(false);
            LogProviderReleased(_logger, entry.AccountId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The provider is already forgotten; a failing close must not block account changes.
            LogProviderDisposeFailed(_logger, entry.AccountId, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Created mail provider for account {AccountId} ({Protocol}).")]
    private static partial void LogProviderCreated(ILogger logger, AccountId accountId, MailProtocol protocol);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Mail provider of account {AccountId} replaced: the caller passed different connection settings.")]
    private static partial void LogProviderReplaced(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Mail provider of account {AccountId} released; disposal is deferred until its open leases end.")]
    private static partial void LogProviderDisposalDeferred(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Released mail provider for account {AccountId}.")]
    private static partial void LogProviderReleased(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the mail provider of account {AccountId} failed.")]
    private static partial void LogProviderDisposeFailed(ILogger logger, AccountId accountId, Exception exception);
}
