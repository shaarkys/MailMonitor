using System.Text;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Operations;
using MailMonitor.Application.Providers;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Tests.Application.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace MailMonitor.Core.Tests.Application;

/// <summary>
/// Editing the server and sign-in details of an existing account: credentials stay with their server, password and settings
/// change together, the cache of another mailbox is reset, and synchronization never mixes the old and the new connection.
/// </summary>
public sealed class AccountConnectionChangeTests : IAsyncDisposable
{
    private const string Inbox = SyncCoordinator.InboxScopeId;

    private readonly InMemoryConfigurationStore _store = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly InMemoryMailboxCache _cache = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
    private readonly HostProviderFactory _servers = new();
    private readonly AccountSyncGate _gate = new();
    private readonly MailProviderRegistry _registry;
    private readonly AccountService _service;
    private readonly SyncCoordinator _coordinator;
    private readonly Lock _completedGate = new();
    private readonly List<SyncCompletedEventArgs> _completed = [];

    public AccountConnectionChangeTests()
    {
        _registry = new MailProviderRegistry([_servers], NullLogger<MailProviderRegistry>.Instance);
        _service = new AccountService(_store, _secrets, _cache, _registry, [], NullLogger<AccountService>.Instance, syncGate: _gate);
        _coordinator = new SyncCoordinator(_service, _store, _cache, _registry, _time, NullLogger<SyncCoordinator>.Instance, jitter: () => 0.5, _gate);
        _coordinator.SyncCompleted += (_, e) =>
        {
            lock (_completedGate)
            {
                _completed.Add(e);
            }
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReadOnlyList<SyncCompletedEventArgs> Completed
    {
        get { lock (_completedGate) { return [.. _completed]; } }
    }

    public async ValueTask DisposeAsync()
    {
        _coordinator.Dispose();
        _service.Dispose();
        await _registry.DisposeAsync();
    }

    // ----- Credentials stay with their server ---------------------------------------------------------

    [Fact]
    public async Task Another_host_without_a_new_password_is_rejected_and_nothing_changes()
    {
        var account = await AddImapAsync();
        _cache.AddMessage(new MessageSummary { Key = new MessageKey(account.Id, "m1") });

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() => _service.UpdateAsync(WithHost(account, "imap.example.net"), Ct));

        Assert.Equal([AccountValidationError.PasswordRequiredForHostChange], ex.Codes);
        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);
        Assert.Equal(1, _cache.MessageCount);
        Assert.Equal("old password", await ReadPasswordAsync());
    }

    [Fact]
    public async Task Another_host_with_an_empty_password_is_rejected()
    {
        var account = await AddImapAsync();

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() =>
            _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), ReadOnlyMemory<byte>.Empty, Ct));

        Assert.Equal([AccountValidationError.PasswordEmpty], ex.Codes);
        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);
    }

    [Fact]
    public async Task Port_security_and_user_name_reuse_the_stored_password()
    {
        var account = await AddImapAsync();

        var updated = await _service.UpdateAsync(
            account with { UserName = "other", Server = new ServerEndpoint("IMAP.example.com", 143, TransportSecurity.StartTlsRequired) }, Ct);

        Assert.Equal(account.Authentication.PasswordReference, updated.Authentication.PasswordReference);
        Assert.Equal("old password", await ReadPasswordAsync());
    }

    [Fact]
    public async Task Another_host_with_a_new_password_saves_both_and_deletes_the_old_password()
    {
        var account = await AddImapAsync();

        var updated = await _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct);

        Assert.Equal("imap.example.net", Assert.Single(_store.Current.Accounts).Server!.Host);
        Assert.NotEqual(account.Authentication.PasswordReference, updated.Authentication.PasswordReference);
        Assert.Equal("new password", await ReadPasswordAsync());
        Assert.Equal(1, _secrets.Count);
    }

    [Fact]
    public async Task When_the_new_password_cannot_be_stored_the_server_is_not_changed()
    {
        var account = await AddImapAsync();
        _cache.AddMessage(new MessageSummary { Key = new MessageKey(account.Id, "m1") });
        _secrets.FailCreates = true;

        await Assert.ThrowsAsync<SecretStoreException>(() =>
            _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct));

        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);
        Assert.Equal("old password", await ReadPasswordAsync());
        Assert.Equal(1, _cache.MessageCount);
    }

    [Fact]
    public async Task When_the_settings_cannot_be_saved_the_old_password_stays_and_the_new_one_is_removed()
    {
        var account = await AddImapAsync();
        _store.SaveFailure = new IOException("disk full");
        var changed = 0;
        _service.AccountsChanged += (_, _) => changed++;

        await Assert.ThrowsAsync<IOException>(() =>
            _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct));

        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);
        Assert.Equal("old password", await ReadPasswordAsync());
        Assert.Equal(1, _secrets.Count);
        Assert.Equal(1, changed); // the cache was already reset: the old mailbox is listed again
    }

    [Fact]
    public async Task When_the_cache_cannot_be_reset_neither_settings_nor_password_change()
    {
        var account = await AddImapAsync();
        _cache.FailDeleteAccountData = true;

        await Assert.ThrowsAsync<IOException>(() =>
            _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct));

        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);
        Assert.Equal("old password", await ReadPasswordAsync());
        Assert.Equal(1, _secrets.Count);
    }

    [Theory]
    [InlineData("imap.example.net", 993, TransportSecurity.ImplicitTls)]
    [InlineData("imap.example.com", 994, TransportSecurity.ImplicitTls)]
    [InlineData("imap.example.com", 993, TransportSecurity.StartTlsRequired)]
    public async Task The_server_of_an_oauth_account_cannot_be_changed(string host, int port, TransportSecurity security)
    {
        var account = await _service.AddAsync(OAuthImap(), Ct);

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() =>
            _service.UpdateAsync(account with { Server = new ServerEndpoint(host, port, security) }, Ct));

        Assert.Equal([AccountValidationError.OAuthServerChangeNotAllowed], ex.Codes);
        Assert.Equal(account.Server, Assert.Single(_store.Current.Accounts).Server);
    }

    [Fact]
    public async Task Switching_to_oauth_cannot_move_the_account_to_another_server()
    {
        var account = await AddImapAsync();
        var edited = WithHost(account, "imap.example.net") with { Authentication = OAuthImap().Authentication };

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() => _service.UpdateAsync(edited, Ct));

        Assert.Equal([AccountValidationError.OAuthServerChangeNotAllowed], ex.Codes);
    }

    [Fact]
    public async Task The_protocol_cannot_be_changed()
    {
        var account = await AddImapAsync();

        var ex = await Assert.ThrowsAsync<AccountValidationException>(() => _service.UpdateAsync(account with { Protocol = MailProtocol.Pop3 }, Ct));

        Assert.Equal([AccountValidationError.ProtocolChangeNotSupported], ex.Codes);
    }

    // ----- Cache --------------------------------------------------------------------------------------

    [Fact]
    public async Task Another_user_name_resets_only_the_cache_of_that_account()
    {
        var account = await AddImapAsync();
        var other = await _service.AddAsync(TestAccounts.Imap("Other"), Ct);
        _cache.AddMessage(new MessageSummary { Key = new MessageKey(account.Id, "m1") });
        _cache.AddMessage(new MessageSummary { Key = new MessageKey(other.Id, "m1") });
        _cache.SetCursor(account.Id, Inbox, "c1");

        await _service.UpdateAsync(account with { UserName = "other" }, Ct);

        Assert.Null(await _cache.GetAsync(new MessageKey(account.Id, "m1"), Ct));
        Assert.Null(_cache.PeekCursor(account.Id, Inbox));
        Assert.NotNull(await _cache.GetAsync(new MessageKey(other.Id, "m1"), Ct));
        Assert.Equal([account.Id], _cache.DeletedAccounts);
    }

    [Fact]
    public async Task Port_security_name_and_case_of_the_host_keep_the_cache()
    {
        var account = await AddImapAsync();
        _cache.AddMessage(new MessageSummary { Key = new MessageKey(account.Id, "m1") });

        // The account signs in with its address: storing that as the user name is the same login.
        await _service.UpdateAsync(
            account with { DisplayName = "Renamed", UserName = account.EmailAddress, Server = new ServerEndpoint("IMAP.example.com", 143, TransportSecurity.StartTlsRequired) }, Ct);

        Assert.Equal(1, _cache.MessageCount);
        Assert.Empty(_cache.DeletedAccounts);
    }

    // ----- Synchronization ----------------------------------------------------------------------------

    [Fact]
    public async Task After_a_host_change_the_new_mailbox_is_listed_as_an_initial_sync_without_new_messages()
    {
        var account = await AddImapAsync();
        _servers.For("imap.example.com").SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "old", "m1"));
        _servers.For("imap.example.net").SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "new", "n1", "n2"));
        await _coordinator.RefreshAsync(account.Id, Ct);

        await _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct);
        await _coordinator.RefreshAsync(account.Id, Ct);

        Assert.Null(_servers.For("imap.example.net").SyncRequests[0].Cursor);
        Assert.Single(_servers.For("imap.example.com").SyncRequests);
        var last = Completed[^1];
        Assert.True(last.WasInitialSync);
        Assert.Equal(last.NewlyDiscovered, last.DiscoveredByInitialSync);
        Assert.Null(await _cache.GetAsync(new MessageKey(account.Id, "m1"), Ct));
        Assert.False((await _cache.GetAsync(new MessageKey(account.Id, "n1"), Ct))!.Local.IsNew);
    }

    [Fact]
    public async Task The_listing_after_a_reset_is_flagged_until_a_cycle_completes_it()
    {
        var account = await AddImapAsync();
        _servers.For("imap.example.com").SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "old", "m1"));
        await _coordinator.RefreshAsync(account.Id, Ct);
        Assert.False(Completed[^1].IsListingAfterReset); // an ordinary first listing

        var page = 0;
        _servers.For("imap.example.net").SyncHandler = (_, _) => ++page switch
        {
            1 => Task.FromResult(Snapshot(account.Id, "p1", "n1") with { Kind = SyncResultKind.Partial, CompleteIdSet = null, HasMore = true }),
            2 => throw new MailProviderException(ProviderErrorCategory.Network, "offline"),
            3 => Task.FromResult(Snapshot(account.Id, "done", "n1", "n2")),
            _ => Task.FromResult(Snapshot(account.Id, "later", "n1", "n2", "n3")),
        };
        await _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct);

        await _coordinator.RefreshAsync(account.Id, Ct);
        Assert.False(Completed[^1].Success);
        Assert.True(Completed[^1].IsListingAfterReset);
        Assert.Equal(["n1"], Completed[^1].DiscoveredByInitialSync.Select(k => k.ProviderMessageId));

        await _coordinator.RefreshAsync(account.Id, Ct);
        Assert.True(Completed[^1].IsListingAfterReset);
        Assert.Equal(["n2"], Completed[^1].DiscoveredByInitialSync.Select(k => k.ProviderMessageId));

        await _coordinator.RefreshAsync(account.Id, Ct);
        Assert.False(Completed[^1].IsListingAfterReset);
        Assert.Equal(["n3"], Completed[^1].NewlyDiscovered.Select(k => k.ProviderMessageId));
        Assert.Empty(Completed[^1].DiscoveredByInitialSync);
    }

    [Fact]
    public async Task A_running_sync_with_the_old_settings_never_writes_into_the_reset_cache()
    {
        var account = await AddImapAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _servers.For("imap.example.com").SyncHandler = async (_, _) =>
        {
            // A provider that does not react to the cancellation and delivers its result late.
            started.TrySetResult();
            await release.Task;
            return Snapshot(account.Id, "old", "m1");
        };
        _servers.For("imap.example.net").SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "new", "n1"));

        var refresh = _coordinator.RefreshAsync(account.Id, Ct);
        await started.Task.WaitAsync(TestWait.Timeout, Ct);
        var update = _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct);
        await TestWait.SettleAsync();
        Assert.False(update.IsCompleted); // the change waits until the old cycle has ended
        Assert.Equal("imap.example.com", Assert.Single(_store.Current.Accounts).Server!.Host);

        release.SetResult();
        await update.WaitAsync(TestWait.Timeout, Ct);
        await refresh.WaitAsync(TestWait.Timeout, Ct);

        Assert.Null(await _cache.GetAsync(new MessageKey(account.Id, "m1"), Ct));
        Assert.NotNull(await _cache.GetAsync(new MessageKey(account.Id, "n1"), Ct));
        Assert.StartsWith("new", _cache.PeekCursor(account.Id, Inbox), StringComparison.Ordinal);
        Assert.DoesNotContain(Completed, c => c.NewlyDiscovered.Contains(new MessageKey(account.Id, "m1")));
        Assert.Single(_servers.For("imap.example.com").SyncRequests);
    }

    [Fact]
    public async Task The_push_wait_of_the_old_server_ends_and_the_new_server_is_synchronized_at_once()
    {
        var account = await AddImapAsync();
        var oldServer = _servers.For("imap.example.com");
        oldServer.Capabilities = ProviderCapabilities.PushNotifications;
        var pushEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldServer.PushHandler = async (_, _, token) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                pushEnded.TrySetResult();
            }

            return false;
        };
        await _coordinator.StartAsync(Ct);
        await TestWait.UntilAsync(() => oldServer.PushWaits >= 1, "push wait on the old server");

        await _service.UpdateWithPasswordAsync(WithHost(account, "imap.example.net"), "new password"u8.ToArray(), Ct);

        await pushEnded.Task.WaitAsync(TestWait.Timeout, Ct);
        await TestWait.UntilAsync(() => _servers.For("imap.example.net").SyncRequests.Count == 1, "sync of the new server");
        await TestWait.UntilAsync(() => oldServer.Disposed, "old connection closed");
        Assert.Single(oldServer.SyncRequests);
        await _coordinator.StopAsync(Ct);
    }

    [Fact]
    public async Task A_port_change_restarts_at_once_and_keeps_the_cursor()
    {
        var account = await AddImapAsync();
        var server = _servers.For("imap.example.com");
        server.SyncHandler = (_, _) => Task.FromResult(Snapshot(account.Id, "c1", "m1"));
        await _coordinator.StartAsync(Ct);
        await TestWait.UntilAsync(() => Completed.Count == 1, "first sync");

        await _service.UpdateAsync(account with { Server = account.Server! with { Port = 143, Security = TransportSecurity.StartTlsRequired } }, Ct);

        await TestWait.UntilAsync(() => Completed.Count == 2, "sync with the new port");
        Assert.Equal("c1", server.SyncRequests[1].Cursor);
        Assert.False(Completed[1].WasInitialSync);
        Assert.Equal(1, _cache.MessageCount);
        await _coordinator.StopAsync(Ct);
    }

    // ----- Operations ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_operation_on_a_message_of_the_previous_mailbox_is_rejected()
    {
        var account = await AddImapAsync(AccessMode.Manage);
        var key = new MessageKey(account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key });
        using var operations = new MessageOperationService(
            _service, _registry, _cache, Substitute.For<ISyncCoordinator>(), NullLogger<MessageOperationService>.Instance, _gate);
        _servers.For("imap.example.com").Capabilities = ProviderCapabilities.PermanentDelete;

        await _service.UpdateAsync(account with { UserName = "other" }, Ct);
        var result = await operations.ExecuteAsync(
            new MessageOperationRequest { OperationId = Guid.NewGuid(), AccountId = account.Id, Kind = MessageOperationKind.DeletePermanently, Messages = [key] }, Ct);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(OperationState.Rejected, outcome.State);
        Assert.Equal(MessageOperationService.RejectionCodes.MailboxChanged, outcome.ErrorCode);
        Assert.Empty(_servers.For("imap.example.com").ExecuteRequests);
    }

    [Fact]
    public async Task Pending_deletions_of_the_previous_mailbox_are_forgotten_not_confirmed()
    {
        var account = await AddImapAsync(AccessMode.Manage);
        var key = new MessageKey(account.Id, "m1");
        _cache.AddMessage(new MessageSummary { Key = key });
        var server = _servers.For("imap.example.com");
        server.Capabilities = ProviderCapabilities.PermanentDelete;
        server.ExecuteHandler = (request, _) => Task.FromResult(new MessageOperationResult(
            request.OperationId, [.. request.Messages.Select(k => new MessageOperationOutcome(k, OperationState.Pending))]));
        using var operations = new MessageOperationService(
            _service, _registry, _cache, Substitute.For<ISyncCoordinator>(), NullLogger<MessageOperationService>.Instance, _gate);
        await operations.ExecuteAsync(
            new MessageOperationRequest { OperationId = Guid.NewGuid(), AccountId = account.Id, Kind = MessageOperationKind.DeletePermanently, Messages = [key] }, Ct);
        Assert.Equal(1, operations.PendingVerificationCount);

        await _service.UpdateAsync(account with { UserName = "other" }, Ct);

        Assert.Equal(0, operations.PendingVerificationCount);
    }

    private async Task<AccountSettings> AddImapAsync(AccessMode accessMode = AccessMode.ReadOnly)
    {
        var account = await _service.AddAsync(TestAccounts.Imap() with { AccessMode = accessMode }, Ct);
        return await _service.SetPasswordAsync(account.Id, "old password"u8.ToArray(), Ct);
    }

    private async Task<string?> ReadPasswordAsync()
    {
        var reference = Assert.NotNull(Assert.Single(_store.Current.Accounts).Authentication.PasswordReference);
        return await _secrets.ReadAsync(reference, Ct) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static AccountSettings WithHost(AccountSettings account, string host) => account with { Server = account.Server! with { Host = host } };

    private static AccountSettings OAuthImap() => TestAccounts.Imap() with { Authentication = TestAccounts.Graph().Authentication };

    private static SyncResult Snapshot(AccountId accountId, string cursor, params string[] ids) => new()
    {
        Kind = SyncResultKind.CompleteSnapshot,
        Upserts = [.. ids.Select(id => new MessageSummary { Key = new MessageKey(accountId, id), IsRead = false })],
        CompleteIdSet = ids,
        NextCursor = cursor,
    };

    /// <summary>One scriptable provider per host name, so tests see which server was contacted.</summary>
    private sealed class HostProviderFactory : IMailProviderFactory
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, FakeMailProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

        public FakeMailProvider For(string host)
        {
            lock (_gate)
            {
                if (!_providers.TryGetValue(host, out var provider))
                {
                    provider = new FakeMailProvider(default);
                    _providers[host] = provider;
                }

                return provider;
            }
        }

        public bool Supports(MailProtocol protocol) => true;

        public ProviderCapabilities GetExpectedCapabilities(AccountSettings account) => ProviderCapabilities.None;

        public IMailProvider Create(AccountSettings account) => For(account.Server!.Host);
    }
}
