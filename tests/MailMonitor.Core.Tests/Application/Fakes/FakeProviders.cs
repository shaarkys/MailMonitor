using MailMonitor.Application.Abstractions;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;

namespace MailMonitor.Core.Tests.Application.Fakes;

/// <summary>
/// Scriptable provider that records calls and the number of concurrently running syncs. It implements
/// <see cref="IPushNotifyingMailProvider"/>; the coordinator uses push only when <see cref="Capabilities"/> declares
/// <see cref="ProviderCapabilities.PushNotifications"/>.
/// </summary>
internal sealed class FakeMailProvider : IMailProvider, IPushNotifyingMailProvider
{
    private readonly Lock _gate = new();
    private readonly List<SyncRequest> _syncRequests = [];
    private readonly List<MessageOperationRequest> _executeRequests = [];
    private int _activeSyncs;
    private int _pushWaits;
    private int _rawDownloads;

    public FakeMailProvider(AccountId accountId, ProviderCapabilities capabilities = ProviderCapabilities.None)
    {
        AccountId = accountId;
        Capabilities = capabilities;
    }

    public AccountId AccountId { get; }

    public ProviderCapabilities Capabilities { get; set; }

    /// <summary>Handles synchronization; defaults to an empty complete snapshot with cursor "c1".</summary>
    public Func<SyncRequest, CancellationToken, Task<SyncResult>> SyncHandler { get; set; } =
        (request, _) => Task.FromResult(new SyncResult { Kind = SyncResultKind.CompleteSnapshot, CompleteIdSet = [], NextCursor = "c1" });

    public Func<MessageOperationRequest, CancellationToken, Task<MessageOperationResult>> ExecuteHandler { get; set; } =
        (request, _) => Task.FromResult(new MessageOperationResult(
            request.OperationId,
            [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Confirmed))]));

    /// <summary>Handles push waits; defaults to "no push available" (returns false immediately).</summary>
    public Func<string?, TimeSpan, CancellationToken, Task<bool>> PushHandler { get; set; } = (_, _, _) => Task.FromResult(false);

    /// <summary>Number of <see cref="WaitForChangesAsync"/> calls.</summary>
    public int PushWaits => Volatile.Read(ref _pushWaits);

    public int MaxConcurrentSyncs { get; private set; }

    public bool Disposed { get; private set; }

    public IReadOnlyList<SyncRequest> SyncRequests
    {
        get { lock (_gate) { return [.. _syncRequests]; } }
    }

    public IReadOnlyList<MessageOperationRequest> ExecuteRequests
    {
        get { lock (_gate) { return [.. _executeRequests]; } }
    }

    public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ConnectionTestResult(true, Capabilities));

    public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MailFolder>>([new MailFolder("inbox", "Inbox", FolderRole.Inbox, FolderKind.Folder)]);

    public async Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _syncRequests.Add(request);
            _activeSyncs++;
            MaxConcurrentSyncs = Math.Max(MaxConcurrentSyncs, _activeSyncs);
        }

        try
        {
            return await SyncHandler(request, cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _activeSyncs--;
            }
        }
    }

    public Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);

    /// <summary>Handles raw downloads; null (default) = not supported.</summary>
    public Func<MessageKey, Stream, long, CancellationToken, Task>? RawHandler { get; set; }

    /// <summary>Number of <see cref="DownloadRawMessageAsync"/> calls.</summary>
    public int RawDownloads => Volatile.Read(ref _rawDownloads);

    public Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _rawDownloads);
        return RawHandler is { } handler
            ? handler(key, destination, maxBytes, cancellationToken)
            : throw new MailProviderException(ProviderErrorCategory.NotSupported, "Not supported by the fake.");
    }

    public Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _executeRequests.Add(request);
        }

        return ExecuteHandler(request, cancellationToken);
    }

    public Task<bool> WaitForChangesAsync(string? folderId, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pushWaits);
        return PushHandler(folderId, maxWait, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Registry handing out (and recording) fake providers; one per account.</summary>
internal sealed class FakeProviderRegistry : IMailProviderRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AccountId, FakeMailProvider> _providers = [];
    private readonly List<AccountId> _released = [];
    private int _openLeases;

    public Func<AccountSettings, FakeMailProvider>? Factory { get; set; }

    public ProviderCapabilities DefaultCapabilities { get; set; } = ProviderCapabilities.None;

    /// <summary>When set, <see cref="AcquireProvider"/> throws this exception.</summary>
    public Exception? GetProviderFailure { get; set; }

    public IReadOnlyList<AccountId> Released
    {
        get { lock (_gate) { return [.. _released]; } }
    }

    public int GetProviderCalls { get; private set; }

    /// <summary>Leases handed out and not yet disposed.</summary>
    public int OpenLeases => Volatile.Read(ref _openLeases);

    public FakeMailProvider For(AccountId accountId)
    {
        lock (_gate)
        {
            if (!_providers.TryGetValue(accountId, out var provider))
            {
                provider = new FakeMailProvider(accountId, DefaultCapabilities);
                _providers[accountId] = provider;
            }

            return provider;
        }
    }

    public MailProviderLease AcquireProvider(AccountSettings account)
    {
        if (GetProviderFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            GetProviderCalls++;
            if (!_providers.TryGetValue(account.Id, out var provider))
            {
                provider = Factory?.Invoke(account) ?? new FakeMailProvider(account.Id, DefaultCapabilities);
                _providers[account.Id] = provider;
            }

            Interlocked.Increment(ref _openLeases);
            return new MailProviderLease(provider, () => Interlocked.Decrement(ref _openLeases));
        }
    }

    public Task ReleaseAsync(AccountId accountId)
    {
        lock (_gate)
        {
            _released.Add(accountId);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Account service backed by an <see cref="InMemoryConfigurationStore"/>; only reads are supported.</summary>
internal sealed class FakeAccountService(InMemoryConfigurationStore store) : IAccountService
{
    public event EventHandler? AccountsChanged;

    public void SetAccounts(params AccountSettings[] accounts)
    {
        store.Current = store.Current with { Accounts = accounts };
    }

    public void RaiseAccountsChanged() => AccountsChanged?.Invoke(this, EventArgs.Empty);

    public Task<IReadOnlyList<AccountSettings>> GetAccountsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(store.Current.Accounts);

    public Task<AccountSettings> AddAsync(AccountSettings account, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AccountSettings> UpdateAsync(AccountSettings account, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AccountSettings> UpdateWithPasswordAsync(AccountSettings account, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task RemoveAsync(AccountId accountId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AccountSettings> DuplicateAsync(AccountId accountId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task SetEnabledAsync(AccountId accountId, bool enabled, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AccountSettings> SetPasswordAsync(AccountId accountId, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>Account builders.</summary>
internal static class TestAccounts
{
    public static AccountSettings Mock(string name = "Mock", AccessMode accessMode = AccessMode.ReadOnly) => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Mock,
        AccessMode = accessMode,
        PollInterval = TimeSpan.FromMinutes(5),
    };

    public static AccountSettings Imap(string name = "IMAP") => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.Imap,
        EmailAddress = "user@example.com",
        Server = new ServerEndpoint("imap.example.com", 993, TransportSecurity.ImplicitTls),
        Authentication = new AuthenticationSettings { Kind = AuthenticationKind.Password },
    };

    public static AccountSettings Graph(string name = "Graph") => new()
    {
        Id = AccountId.New(),
        DisplayName = name,
        Protocol = MailProtocol.MicrosoftGraph,
        EmailAddress = "user@example.org",
        Authentication = new AuthenticationSettings
        {
            Kind = AuthenticationKind.OAuth2,
            OAuth = new OAuthAccountSettings { RegistrationId = "microsoft", ProviderAccountId = "home-account-id" },
        },
    };
}
