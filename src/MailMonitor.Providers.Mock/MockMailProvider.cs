using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;

namespace MailMonitor.Providers.Mock;

/// <summary>
/// Deterministic synthetic mailbox for development, demos and tests. Content derives from a seed
/// computed from the account ID; new mail "arrives" every <see cref="MockMailbox.ArrivalInterval"/>
/// after the instance was created, measured with the injected <see cref="TimeProvider"/>. No network
/// access. Behaviour variants are selected with <see cref="AccountSettings.PresetId"/> (see
/// <see cref="MockPresets"/>).
/// </summary>
public sealed class MockMailProvider : IMailProvider
{
    public const ProviderCapabilities SupportedCapabilities =
        ProviderCapabilities.Folders
        | ProviderCapabilities.ServerReadState
        | ProviderCapabilities.MarkReadUnread
        | ProviderCapabilities.FlagUnflag
        | ProviderCapabilities.MoveToTrash
        | ProviderCapabilities.RestoreFromTrash
        | ProviderCapabilities.Archive
        | ProviderCapabilities.ReportSpam
        | ProviderCapabilities.MoveToFolder
        | ProviderCapabilities.HeadersOnlyRetrieval
        | ProviderCapabilities.IncrementalSync
        | ProviderCapabilities.RawMime
        | ProviderCapabilities.ExactSize
        | ProviderCapabilities.ReportsDeletions;

    private const string FallbackRecipient = "monitor@example.test";

    private readonly Lock _gate = new();
    private readonly MockMailbox _mailbox;
    private readonly TimeProvider _time;
    private readonly TimeSpan _latency;
    private readonly MockBehavior _behavior;
    private long _syncCalls;
    private bool _disposed;

    public MockMailProvider(AccountSettings account, TimeProvider timeProvider, MockProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (account.Protocol != MailProtocol.Mock)
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "The mock provider only serves mock accounts.");
        }

        AccountId = account.Id;
        _time = timeProvider;
        _latency = options?.SimulatedLatency is { } latency && latency > TimeSpan.Zero ? latency : TimeSpan.Zero;
        _behavior = MockPresets.Parse(account.PresetId);
        Seed = ComputeSeed(account.Id);

        var messageCount = _behavior == MockBehavior.Large ? MockMailbox.LargeMessageCount : MockMailbox.DefaultMessageCount;
        _mailbox = new MockMailbox(account.Id, Seed, Recipient(account), messageCount, timeProvider.GetUtcNow());
    }

    public AccountId AccountId { get; }

    public ProviderCapabilities Capabilities => SupportedCapabilities;

    /// <summary>Seed derived from the account ID; equal IDs always produce equal mailboxes.</summary>
    public int Seed { get; }

    /// <summary>Stable FNV-1a hash of the account ID (string.GetHashCode is randomized per process).</summary>
    public static int ComputeSeed(AccountId accountId)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var b in accountId.Value.ToByteArray())
            {
                hash = (hash ^ b) * 16777619u;
            }

            return (int)hash;
        }
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ThrowIfDisposed();
            return _behavior == MockBehavior.AuthenticationError
                ? new ConnectionTestResult(false, SupportedCapabilities, ProviderErrorCategory.AuthenticationFailed, "The mock server rejected the credentials.")
                : new ConnectionTestResult(true, SupportedCapabilities);
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // There is no connection; the mailbox state lives as long as the instance.
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken)
    {
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfAuthenticationError();
            _mailbox.DeliverArrivals(_time.GetUtcNow());
            return _mailbox.GetFolders();
        }
    }

    public async Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfAuthenticationError();

            var call = ++_syncCalls;
            if (_behavior == MockBehavior.Flaky && call % 3 == 0)
            {
                throw new MailProviderException(ProviderErrorCategory.Network, "The mock server connection was reset (simulated).");
            }

            var folderId = request.FolderId ?? MockMailbox.InboxId;
            if (!MockMailbox.IsKnownFolder(folderId))
            {
                throw new MailProviderException(ProviderErrorCategory.NotFound, "The folder does not exist.");
            }

            _mailbox.DeliverArrivals(_time.GetUtcNow());

            if (request.Cursor is null)
            {
                return _mailbox.Snapshot(folderId, Math.Max(1, request.InitialMessageLimit));
            }

            if (!_mailbox.TryParseCursor(request.Cursor, out var version))
            {
                return new SyncResult { Kind = SyncResultKind.CursorInvalid, FolderId = folderId };
            }

            return _mailbox.Incremental(folderId, version);
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken)
    {
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);
        MockMessage message;
        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfAuthenticationError();
            message = FindRequired(key);
        }

        // Content generation depends only on immutable message fields.
        return MockMimeWriter.Build(message).Headers;
    }

    public async Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);

        MockMessage message;
        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfAuthenticationError();
            message = FindRequired(key);
        }

        var content = MockMimeWriter.Build(message).Content;
        if (content.LongLength > maxBytes)
        {
            throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The message exceeds the configured download size limit.");
        }

        await destination.WriteAsync(content, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await SimulateLatencyAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfAuthenticationError();
            _mailbox.DeliverArrivals(_time.GetUtcNow());

            var outcomes = new List<MessageOperationOutcome>(request.Messages.Count);
            foreach (var key in request.Messages)
            {
                if (request.Kind == MessageOperationKind.DeletePermanently)
                {
                    outcomes.Add(new MessageOperationOutcome(key, OperationState.Failed, nameof(ProviderErrorCategory.NotSupported), "Permanent deletion is not supported."));
                    continue;
                }

                if (key.AccountId != AccountId || _mailbox.Find(key) is not { } message)
                {
                    outcomes.Add(new MessageOperationOutcome(key, OperationState.Failed, nameof(ProviderErrorCategory.NotFound), "The message does not exist."));
                    continue;
                }

                var error = _mailbox.Apply(message, request.Kind, request.TargetFolderId);
                outcomes.Add(error is null
                    ? new MessageOperationOutcome(key, OperationState.Confirmed)
                    : new MessageOperationOutcome(key, OperationState.Failed, error, "The operation was rejected by the mock server."));
            }

            return new MessageOperationResult(request.OperationId, outcomes);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Number of messages currently held (tests and diagnostics).</summary>
    internal int MessageCount
    {
        get
        {
            lock (_gate)
            {
                return _mailbox.MessageCount;
            }
        }
    }

    private static MailAddress Recipient(AccountSettings account)
    {
        var address = account.EmailAddress;

        // Configuration is untrusted: only a plain printable-ASCII address is copied into generated headers.
        var usable = !string.IsNullOrEmpty(address)
            && address.Length <= 254
            && address.Count(c => c == '@') == 1
            && address.All(c => c is > ' ' and <= '~' and not '<' and not '>' and not '"');
        return new MailAddress(account.DisplayName, usable ? address! : FallbackRecipient);
    }

    private MockMessage FindRequired(MessageKey key) =>
        _mailbox.Find(key) ?? throw new MailProviderException(ProviderErrorCategory.NotFound, "The message does not exist.");

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ThrowIfAuthenticationError()
    {
        if (_behavior == MockBehavior.AuthenticationError)
        {
            throw new MailProviderException(ProviderErrorCategory.AuthenticationFailed, "The mock server rejected the credentials (simulated).");
        }
    }

    private Task SimulateLatencyAsync(CancellationToken cancellationToken) =>
        _latency > TimeSpan.Zero ? Task.Delay(_latency, _time, cancellationToken) : Task.CompletedTask;
}
