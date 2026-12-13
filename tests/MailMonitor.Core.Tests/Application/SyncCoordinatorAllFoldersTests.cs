using Xunit;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Storage;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MailMonitor.Core.Tests.Application;

/// <summary><see cref="AccountSettings.MonitorAllFolders"/>: folders are discovered from the provider on every cycle.</summary>
public sealed class SyncCoordinatorAllFoldersTests : IDisposable
{
    private readonly InMemoryConfigurationStore _store = new();
    private readonly InMemoryMailboxCache _cache = new();
    private readonly FolderProvider _provider = new();
    private readonly SyncCoordinator _coordinator;
    private readonly FakeAccountService _accounts;

    public SyncCoordinatorAllFoldersTests()
    {
        _accounts = new FakeAccountService(_store);
        _coordinator = new SyncCoordinator(
            _accounts,
            _store,
            _cache,
            new SingleProviderRegistry(_provider),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero)),
            NullLogger<SyncCoordinator>.Instance);
    }

    public void Dispose() => _coordinator.Dispose();

    private static MailFolder Folder(string id, FolderRole role = FolderRole.None) => new(id, id, role, FolderKind.Folder);

    private AccountSettings AddAccount(Func<AccountSettings, AccountSettings> customize)
    {
        var account = customize(TestAccounts.Imap());
        _accounts.SetAccounts(account);
        return account;
    }

    [Fact]
    public async Task All_folders_synchronizes_every_discovered_folder_except_the_excluded_roles()
    {
        _provider.Folders =
        [
            Folder("Archive", FolderRole.Archive),
            Folder("INBOX", FolderRole.Inbox),
            Folder("Trash", FolderRole.Trash),
            Folder("Junk", FolderRole.Junk),
            Folder("Drafts", FolderRole.Drafts),
            Folder("Sent", FolderRole.Sent),
            Folder("Projects"),
        ];
        var account = AddAccount(a => a with { MonitorAllFolders = true, AllFolders = new AllFoldersMonitoringOptions { IncludeSent = true } });

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        // The inbox keeps the default scope (null request = provider inbox) and comes first.
        Assert.Equal([null, "Archive", "Sent", "Projects"], _provider.Requests.Select(r => r.FolderId));
        Assert.Equal("c-inbox", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
        Assert.Equal("c-Projects", _cache.PeekCursor(account.Id, "Projects"));
        Assert.Null(_cache.PeekCursor(account.Id, "Trash"));
        Assert.Equal(AccountConnectionState.Idle, (await _cache.GetStatusAsync(account.Id, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task All_folders_is_bounded()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), .. Enumerable.Range(0, MonitoredFolderSelection.MaxFolders + 20).Select(i => Folder("F" + i))];
        var account = AddAccount(a => a with { MonitorAllFolders = true });

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(MonitoredFolderSelection.MaxFolders, _provider.Requests.Count);
        Assert.Null(_provider.Requests[0].FolderId);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_selected_is_skipped_without_failing_the_cycle()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Parent"), Folder("Projects")];
        _provider.Failures["Parent"] = new MailProviderException(ProviderErrorCategory.NotFound, "no select");
        var account = AddAccount(a => a with { MonitorAllFolders = true });

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal([null, "Parent", "Projects"], _provider.Requests.Select(r => r.FolderId));
        Assert.Equal("c-Projects", _cache.PeekCursor(account.Id, "Projects"));
        var status = await _cache.GetStatusAsync(account.Id, TestContext.Current.CancellationToken);
        Assert.Equal(AccountConnectionState.Idle, status!.State);
    }

    [Fact]
    public async Task A_connection_failure_in_a_discovered_folder_still_fails_the_cycle()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Projects")];
        _provider.Failures["Projects"] = new MailProviderException(ProviderErrorCategory.Network, "down");
        var account = AddAccount(a => a with { MonitorAllFolders = true });

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var status = await _cache.GetStatusAsync(account.Id, TestContext.Current.CancellationToken);
        Assert.Equal(AccountConnectionState.Error, status!.State);
    }

    [Fact]
    public async Task Turning_all_folders_off_removes_the_messages_and_cursors_of_folders_no_longer_monitored()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Archive", FolderRole.Archive), Folder("Projects")];
        var account = AddAccount(a => a with { MonitorAllFolders = true });
        _provider.MessageAccount = account.Id;
        var accountQuery = new MessageQuery { Accounts = [account.Id] };

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);
        Assert.Equal(3, await _cache.CountAsync(accountQuery with { UnreadOnly = true }, TestContext.Current.CancellationToken));

        _accounts.SetAccounts(account with { MonitorAllFolders = false });
        await _coordinator.ReloadAccountsAsync(TestContext.Current.CancellationToken);
        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var remaining = await _cache.QueryAsync(accountQuery, TestContext.Current.CancellationToken);
        Assert.Equal(["m-inbox"], remaining.Select(m => m.Summary.Key.ProviderMessageId));
        Assert.Equal(1, await _cache.CountAsync(accountQuery with { UnreadOnly = true }, TestContext.Current.CancellationToken));
        Assert.Equal("c-inbox", _cache.PeekCursor(account.Id, SyncCoordinator.InboxScopeId));
        Assert.Null(_cache.PeekCursor(account.Id, "Archive"));
        Assert.Null(_cache.PeekCursor(account.Id, "Projects"));
    }

    [Fact]
    public async Task A_folder_that_disappears_from_the_server_is_removed_from_the_cache()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Projects"), Folder("Old")];
        var account = AddAccount(a => a with { MonitorAllFolders = true });
        _provider.MessageAccount = account.Id;
        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Projects")];
        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        var remaining = await _cache.QueryAsync(new MessageQuery { Accounts = [account.Id] }, TestContext.Current.CancellationToken);
        Assert.Equal(["m-Projects", "m-inbox"], remaining.Select(m => m.Summary.Key.ProviderMessageId).Order(StringComparer.Ordinal));
        Assert.Null(_cache.PeekCursor(account.Id, "Old"));
    }

    [Fact]
    public async Task Without_monitor_all_folders_the_folder_list_is_not_requested()
    {
        _provider.Folders = [Folder("INBOX", FolderRole.Inbox), Folder("Projects")];
        var account = AddAccount(a => a);

        await _coordinator.RefreshAsync(account.Id, TestContext.Current.CancellationToken);

        Assert.Equal(0, _provider.FolderListings);
        Assert.Equal([null], _provider.Requests.Select(r => r.FolderId));
    }

    private sealed class SingleProviderRegistry(IMailProvider provider) : IMailProviderRegistry
    {
        public MailProviderLease AcquireProvider(AccountSettings account) => new(provider);

        public Task ReleaseAsync(AccountId accountId) => Task.CompletedTask;
    }

    private sealed class FolderProvider : IMailProvider
    {
        private readonly Lock _gate = new();
        private readonly List<SyncRequest> _requests = [];
        private int _folderListings;

        public IReadOnlyList<MailFolder> Folders { get; set; } = [];

        public Dictionary<string, MailProviderException> Failures { get; } = new(StringComparer.Ordinal);

        /// <summary>When set, every folder listing returns one message ("m-" + folder) of this account.</summary>
        public AccountId? MessageAccount { get; set; }

        public IReadOnlyList<SyncRequest> Requests
        {
            get { lock (_gate) { return [.. _requests]; } }
        }

        public int FolderListings => Volatile.Read(ref _folderListings);

        public AccountId AccountId { get; } = AccountId.New();

        public ProviderCapabilities Capabilities => ProviderCapabilities.None;

        public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ConnectionTestResult(true, Capabilities));

        public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _folderListings);
            return Task.FromResult(Folders);
        }

        public Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _requests.Add(request);
            }

            if (request.FolderId is { } folder && Failures.TryGetValue(folder, out var failure))
            {
                return Task.FromException<SyncResult>(failure);
            }

            if (MessageAccount is { } account)
            {
                var id = "m-" + (request.FolderId ?? "inbox");
                return Task.FromResult(new SyncResult
                {
                    Kind = SyncResultKind.CompleteSnapshot,
                    Upserts = [new MessageSummary { Key = new MessageKey(account, id), Subject = id, ReceivedUtc = DateTimeOffset.UnixEpoch, IsRead = false }],
                    CompleteIdSet = [id],
                    NextCursor = "c-" + (request.FolderId ?? "inbox"),
                });
            }

            return Task.FromResult(new SyncResult
            {
                Kind = SyncResultKind.CompleteSnapshot,
                CompleteIdSet = [],
                NextCursor = "c-" + (request.FolderId ?? "inbox"),
            });
        }

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
