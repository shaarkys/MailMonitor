using System.Diagnostics;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Providers.MailKit.Internal;
using Microsoft.Extensions.Logging;
using MimeKit;
using MailFolder = MailMonitor.Core.Messages.MailFolder;
using MessageSummary = MailMonitor.Core.Messages.MessageSummary;

namespace MailMonitor.Providers.MailKit.Imap;

/// <summary>
/// IMAP provider (docs/providers/imap-pop3.md §5, provider-contract.md). One command connection per instance,
/// serialized by a semaphore because MailKit clients are not thread-safe, plus an optional second connection
/// used only for IDLE (<see cref="IPushNotifyingMailProvider"/>), so waiting for push never blocks
/// synchronization or operations.
/// <list type="bullet">
/// <item>Scanning opens folders read-only (EXAMINE) and fetches metadata only (envelope, flags, size, internal
/// date, body structure, selected headers); message content is read with <c>BODY.PEEK</c>, so \Seen is never set.</item>
/// <item>Message keys are <c>"{folder}\n{uidvalidity}\n{uid}"</c>; cursors are <c>"{uidvalidity}:{highestmodseq}:{uidnext}"</c>.</item>
/// <item>Moves use <c>UID MOVE</c>, or with UIDPLUS only <c>UID COPY</c> + <c>\Deleted</c> + <c>UID EXPUNGE</c> of exactly
/// the copied UIDs. Without MOVE and UIDPLUS nothing is moved or deleted; a plain <c>EXPUNGE</c> is never sent.</item>
/// </list>
/// </summary>
public sealed partial class ImapMailProvider : IMailProvider, IPushNotifyingMailProvider
{
    /// <summary>Capabilities of every authenticated IMAP4rev1 server (capabilities.md §2); also the pre-connection estimate.</summary>
    public const ProviderCapabilities BaseCapabilities =
        ProviderCapabilities.Folders
        | ProviderCapabilities.ServerReadState
        | ProviderCapabilities.MarkReadUnread
        | ProviderCapabilities.FlagUnflag
        | ProviderCapabilities.HeadersOnlyRetrieval
        | ProviderCapabilities.RawMime
        | ProviderCapabilities.ExactSize;

    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(10);

    private readonly ProviderContext _context;
    private readonly AccountSettings _account;
    private readonly MailKitProviderOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _idleGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, FlagWindow> _flagWindows = new(StringComparer.Ordinal);
    private readonly MessageSummaryItems _summaryItems =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size
        | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure;

    private ImapSession? _session;
    private ImapClient? _idleClient;
    private IMailFolder? _idleFolder;
    private int? _idleBaselineCount;
    private long _capabilities = (long)BaseCapabilities;
    private volatile bool _disposed;

    internal ImapMailProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _account = context.Account;
        _options = context.Options;
        _time = context.Time;
        _logger = context.Logger;
        AccountId = _account.Id;
    }

    public AccountId AccountId { get; }

    public ProviderCapabilities Capabilities => (ProviderCapabilities)Interlocked.Read(ref _capabilities);

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A test always uses a fresh connection so it proves the current settings and credentials.
            await ResetSessionAsync(quit: true).ConfigureAwait(false);
            var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
            var folder = session.Client.Inbox;
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult(true, Capabilities);
        }
        catch (OperationCanceledException)
        {
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            var mapped = ProviderErrors.Map(ex);
            return new ConnectionTestResult(false, Capabilities, mapped.Category, mapped.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResetSessionAsync(quit: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResetIdleAsync().ConfigureAwait(false);
        }
        finally
        {
            _idleGate.Release();
        }
    }

    public Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken) =>
        RunReadAsync<IReadOnlyList<MailFolder>>(async (session, ct) =>
        {
            var folders = await ImapFolderRoles.ListAsync(session.Client, ct).ConfigureAwait(false);
            session.Roles = ImapFolderRoles.Resolve(session.Client, folders);
            UpdateCapabilities(session);
            return [.. folders.Select(f => ImapFolderRoles.ToMailFolder(f, session.Roles))];
        }, cancellationToken);

    public async Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();
        ImapCursor? cursor = null;
        if (request.Cursor is not null)
        {
            if (!ImapCursor.TryParse(request.Cursor, out var parsed))
            {
                LogCursorUnparsable(_logger, AccountId);
                return new SyncResult { Kind = SyncResultKind.CursorInvalid, FolderId = request.FolderId };
            }

            cursor = parsed;
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await RunReadAsync((session, ct) => SynchronizeCoreAsync(session, request, cursor, ct), cancellationToken).ConfigureAwait(false);
        LogSyncCompleted(_logger, AccountId, result.Kind, result.Upserts.Count, result.Removed.Count, result.CompleteIdSet?.Count, result.HasMore, stopwatch.Elapsed);
        return result;
    }

    public Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken)
    {
        var id = ParseOwnKey(key);
        return RunReadAsync<IReadOnlyList<KeyValuePair<string, string>>>(async (session, ct) =>
        {
            var folder = await OpenMessageFolderAsync(session, id, FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            // BODY.PEEK[HEADER]: never sets \Seen.
            using var stream = await folder.GetStreamAsync(new UniqueId(id.UidValidity, id.Uid), "HEADER", ct).ConfigureAwait(false);
            var headers = await HeaderList.LoadAsync(MessageMetadata.CreateParserOptions(), stream, ct).ConfigureAwait(false);
            return [.. headers.Select(h => new KeyValuePair<string, string>(h.Field, h.Value))];
        }, cancellationToken);
    }

    public async Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var id = ParseOwnKey(key);
        var uid = new UniqueId(id.UidValidity, id.Uid);
        using var content = await RunReadAsync(async (session, ct) =>
        {
            var folder = await OpenMessageFolderAsync(session, id, FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var sizes = await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Size), ct).ConfigureAwait(false);
            var summary = sizes.FirstOrDefault(s => s.UniqueId == uid)
                ?? throw new MailProviderException(ProviderErrorCategory.NotFound, "The message does not exist on the server.");
            if (summary.Size is { } size && size > maxBytes)
            {
                throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The message exceeds the configured download size limit.");
            }

            // BODY.PEEK[]<0.maxBytes+1>: never sets \Seen, and a server that under-reported RFC822.SIZE still
            // cannot make us buffer more than one byte over the limit.
            var stream = await folder.GetStreamAsync(uid, 0, maxBytes == long.MaxValue ? long.MaxValue : maxBytes + 1, ct).ConfigureAwait(false);
            if (stream.Length > maxBytes)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The message exceeds the configured download size limit.");
            }

            return stream;
        }, cancellationToken).ConfigureAwait(false);

        content.Position = 0;
        await content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);
        ThrowIfDisposed();

        var operation = new ImapOperation(request);
        if (operation.RejectAllIfInvalid(AccountId, _account.AccessMode, Capabilities))
        {
            LogOperationRejected(_logger, AccountId, request.OperationId, request.Kind);
            return operation.ToResult();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ImapSession session;
            try
            {
                session = await EnsureLiveSessionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MailProviderException ex)
            {
                // Nothing was sent: server state is unchanged.
                operation.FailPending(ex.Category, ex.Message);
                return operation.ToResult();
            }

            // Capabilities are authoritative only after login and may have shrunk.
            if (!Capabilities.HasFlag(request.Kind.RequiredCapability()))
            {
                operation.RejectPending(ImapOperation.CapabilityMissing, "The server does not support this operation.");
                return operation.ToResult();
            }

            foreach (var group in operation.PendingGroups())
            {
                if (_session is null)
                {
                    try
                    {
                        session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (MailProviderException ex)
                    {
                        operation.Fail(group.Keys, ex.Category, ex.Message);
                        continue;
                    }
                }

                await ExecuteGroupAsync(session, operation, group, cancellationToken).ConfigureAwait(false);
            }

            var result = operation.ToResult();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var confirmed = result.Outcomes.Count(o => o.State == OperationState.Confirmed);
                var failed = result.Outcomes.Count(o => o.State == OperationState.Failed);
                var ambiguous = result.Outcomes.Count(o => o.State == OperationState.Ambiguous);
                LogOperationFinished(_logger, AccountId, request.OperationId, request.Kind, confirmed, failed, ambiguous);
            }
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> WaitForChangesAsync(string? folderId, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (maxWait <= TimeSpan.Zero || !Capabilities.HasFlag(ProviderCapabilities.PushNotifications))
        {
            return false;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = lifetime.Token;
        await _idleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await WaitForChangesCoreAsync(folderId, maxWait, token).ConfigureAwait(false);
        }
        finally
        {
            _idleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifetime.CancelAsync().ConfigureAwait(false);

        // Wait (bounded by the operation timeouts) for running calls so a client is never disposed underneath them.
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ResetSessionAsync(quit: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await _idleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ResetIdleAsync().ConfigureAwait(false);
        }
        finally
        {
            _idleGate.Release();
        }

        _lifetime.Dispose();
    }

    // ---------------------------------------------------------------- connection management

    private async Task<T> RunReadAsync<T>(Func<ImapSession, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await action(session, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // A command cancelled mid-response leaves the connection in an undefined state.
                    await ResetSessionAsync(quit: false).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (ProviderErrors.IsConnectionLoss(ex))
                {
                    await ResetSessionAsync(quit: false).ConfigureAwait(false);
                    if (attempt >= _options.MaxReconnectAttempts)
                    {
                        throw ProviderErrors.Map(ex);
                    }

                    LogReconnecting(_logger, AccountId, attempt + 1, ex);
                }
                catch (Exception ex) when (ex is not MailProviderException and not OutOfMemoryException)
                {
                    throw ProviderErrors.Map(ex);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns the current session after a NOOP proves it is alive; reconnects (bounded) otherwise.</summary>
    private async Task<ImapSession> EnsureLiveSessionAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await session.Client.NoOpAsync(cancellationToken).ConfigureAwait(false);
                return session;
            }
            catch (OperationCanceledException)
            {
                await ResetSessionAsync(quit: false).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await ResetSessionAsync(quit: false).ConfigureAwait(false);
                if (!ProviderErrors.IsConnectionLoss(ex) || attempt >= _options.MaxReconnectAttempts)
                {
                    throw ProviderErrors.Map(ex);
                }

                LogReconnecting(_logger, AccountId, attempt + 1, ex);
            }
        }
    }

    private async Task<ImapSession> EnsureSessionAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (_session is { } existing && existing.Client.IsConnected && existing.Client.IsAuthenticated)
        {
            return existing;
        }

        await ResetSessionAsync(quit: false).ConfigureAwait(false);
        var client = await OpenClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = new ImapSession(client);
            if (client.Capabilities.Contains(ImapCapability.QuickResync) && client.Capabilities.Contains(ImapCapability.Enable))
            {
                await client.EnableAsync(ImapFeatures.QuickResync, cancellationToken).ConfigureAwait(false);
                session.QuickResyncEnabled = true;
            }

            var folders = await ImapFolderRoles.ListAsync(client, cancellationToken).ConfigureAwait(false);
            session.Roles = ImapFolderRoles.Resolve(client, folders);
            _session = session;
            UpdateCapabilities(session);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var serverCapabilities = string.Join(' ', client.Capabilities.Names);
                var roles = string.Join(',', session.Roles.Keys);
                LogSessionEstablished(_logger, AccountId, serverCapabilities, Capabilities, roles);
            }
            return session;
        }
        catch (OperationCanceledException)
        {
            await DiscardClientAsync(client).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await DiscardClientAsync(client).ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }
    }

    /// <summary>Creates, connects (TLS policy) and authenticates a client. Throws <see cref="MailProviderException"/>.</summary>
    private async Task<ImapClient> OpenClientAsync(CancellationToken cancellationToken)
    {
        var oauthResource = MailServiceConnector.ValidateSettings(_context, MailProtocol.Imap);
        var client = new ImapClient();
        try
        {
            await MailServiceConnector.ConnectAsync(client, _context, cancellationToken).ConfigureAwait(false);
            await MailServiceConnector.AuthenticateAsync(client, _context, oauthResource, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException)
        {
            await DiscardClientAsync(client).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await DiscardClientAsync(client).ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }
    }

    private async Task ResetSessionAsync(bool quit)
    {
        var session = _session;
        _session = null;
        if (session is null)
        {
            return;
        }

        if (quit && session.Client.IsConnected)
        {
            try
            {
                session.Client.Timeout = 5000;
                await session.Client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ProtocolException or ImapCommandException or ServiceNotConnectedException or InvalidOperationException)
            {
                LogLogoutFailed(_logger, AccountId, ex);
            }
        }

        await DiscardClientAsync(session.Client).ConfigureAwait(false);
    }

    private static async Task DiscardClientAsync(ImapClient client)
    {
        await MailServiceConnector.CloseQuietlyAsync(client).ConfigureAwait(false);
        client.Dispose();
    }

    private void UpdateCapabilities(ImapSession session)
    {
        var capabilities = BaseCapabilities;
        var canMove = session.Move || session.UidPlus;
        if (canMove)
        {
            capabilities |= ProviderCapabilities.MoveToFolder;
            if (session.Roles.ContainsKey(FolderRole.Trash))
            {
                capabilities |= ProviderCapabilities.MoveToTrash | ProviderCapabilities.RestoreFromTrash;
            }

            if (ArchiveFolder(session) is not null)
            {
                capabilities |= ProviderCapabilities.Archive;
            }

            if (session.Roles.ContainsKey(FolderRole.Junk))
            {
                capabilities |= ProviderCapabilities.ReportSpam;
            }
        }

        // Gmail: deletion semantics depend on the user's Gmail settings; permanent delete is never offered (ADR 0007).
        if (session.UidPlus && !session.IsGmail)
        {
            capabilities |= ProviderCapabilities.PermanentDelete;
        }

        if (session.CondStore || session.QuickResyncEnabled)
        {
            capabilities |= ProviderCapabilities.IncrementalSync;
        }

        if (session.QuickResyncEnabled)
        {
            capabilities |= ProviderCapabilities.ReportsDeletions;
        }

        if (session.Client.Capabilities.Contains(ImapCapability.Idle))
        {
            capabilities |= ProviderCapabilities.PushNotifications;
        }

        Interlocked.Exchange(ref _capabilities, (long)capabilities);
    }

    private static string? ArchiveFolder(ImapSession session) =>
        session.Roles.TryGetValue(FolderRole.Archive, out var archive) ? archive
        : session.IsGmail && session.Roles.TryGetValue(FolderRole.All, out var all) ? all
        : null;

    // ---------------------------------------------------------------- synchronization

    private async Task<SyncResult> SynchronizeCoreAsync(ImapSession session, SyncRequest request, ImapCursor? cursor, CancellationToken cancellationToken)
    {
        var folder = await GetFolderAsync(session, request.FolderId, cancellationToken).ConfigureAwait(false);
        var useQuickResync = session.QuickResyncEnabled && cursor is { HighestModSeq: > 0, UidNext: > 1 };
        var vanished = new List<UniqueId>();
        void OnVanished(object? sender, MessagesVanishedEventArgs e)
        {
            lock (vanished)
            {
                vanished.AddRange(e.UniqueIds);
            }
        }

        // Scanning is read-only (EXAMINE): it can neither set \Seen nor expunge anything.
        folder.MessagesVanished += OnVanished;
        try
        {
            if (useQuickResync)
            {
                var known = new UniqueIdRange(cursor!.Value.UidValidity, 1, cursor.Value.UidNext - 1);
                await folder.OpenAsync(FolderAccess.ReadOnly, cursor.Value.UidValidity, cursor.Value.HighestModSeq, known, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            folder.MessagesVanished -= OnVanished;
        }

        var uidValidity = folder.UidValidity;
        if (uidValidity == 0)
        {
            throw new MailProviderException(ProviderErrorCategory.Protocol, "The server did not report UIDVALIDITY for the folder.");
        }

        var folderName = folder.FullName;
        if (cursor is { } previous && previous.UidValidity != uidValidity)
        {
            LogUidValidityChanged(_logger, AccountId, previous.UidValidity, uidValidity);
            _flagWindows.Remove(folderName);
            return new SyncResult { Kind = SyncResultKind.CursorInvalid, FolderId = request.FolderId };
        }

        var modSeq = session.CondStore && folder.HighestModSeq > 0 ? folder.HighestModSeq : 0UL;
        var limit = Math.Max(1, request.InitialMessageLimit);
        var context = new SyncContext(session, folder, folderName, uidValidity, modSeq, limit, request.FolderId);

        if (cursor is not { } current)
        {
            return await InitialListingAsync(context, cancellationToken).ConfigureAwait(false);
        }

        if (useQuickResync && modSeq > 0)
        {
            List<UniqueId> removedUids;
            lock (vanished)
            {
                removedUids = [.. vanished.Where(u => u.Id < current.UidNext).Distinct()];
            }

            return await QuickResyncAsync(context, current, removedUids, cancellationToken).ConfigureAwait(false);
        }

        return await SnapshotAsync(context, current, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SyncResult> InitialListingAsync(SyncContext context, CancellationToken cancellationToken)
    {
        var all = await SearchAllAsync(context.Folder, cancellationToken).ConfigureAwait(false);
        var newest = all.Count > context.Limit ? all.GetRange(all.Count - context.Limit, context.Limit) : all;
        var upserts = await FetchSummariesAsync(context, newest, cancellationToken).ConfigureAwait(false);
        var window = GetFlagWindow(context.FolderName, context.UidValidity, reset: true);
        Remember(window, upserts);

        return new SyncResult
        {
            // UID SEARCH ALL returned the complete ID set even when headers were read only for the newest messages
            // (provider-contract.md §4.5, §4.6). The snapshot matters: it is what removes messages cached under an
            // earlier UIDVALIDITY after a resync, and on a QRESYNC server no later step would ever remove them.
            Kind = SyncResultKind.CompleteSnapshot,
            FolderId = context.RequestFolderId,
            Upserts = upserts,
            CompleteIdSet = Keys(context, all),
            NextCursor = new ImapCursor(context.UidValidity, context.ModSeq, NextUidNext(context.Folder, all, null)).Format(),
        };
    }

    private async Task<SyncResult> SnapshotAsync(SyncContext context, ImapCursor cursor, CancellationToken cancellationToken)
    {
        var all = await SearchAllAsync(context.Folder, cancellationToken).ConfigureAwait(false);
        var (newPage, hasMore) = PageNew(all.Where(u => u.Id >= cursor.UidNext), context.Limit);
        var upserts = new List<MessageSummary>();
        var window = GetFlagWindow(context.FolderName, context.UidValidity, reset: false);

        if (context.ModSeq > 0 && cursor.HighestModSeq > 0)
        {
            // CONDSTORE: only messages whose flags changed since the cursor's mod-sequence.
            if (context.ModSeq != cursor.HighestModSeq && cursor.UidNext > 1)
            {
                upserts.AddRange(await FetchChangedSinceAsync(context, cursor, cancellationToken).ConfigureAwait(false));
            }
        }
        else
        {
            // No CONDSTORE: compare the flags of the newest known messages with what this instance saw before
            // (provider-contract.md §4.5). After a restart the window is empty and those messages are re-read once.
            var known = all.Where(u => u.Id < cursor.UidNext).ToList();
            var tail = known.Count > context.Limit ? known.GetRange(known.Count - context.Limit, context.Limit) : known;
            var flags = await FetchFlagsAsync(context.Folder, tail, cancellationToken).ConfigureAwait(false);
            var changed = flags
                .Where(f => !window.Flags.TryGetValue(f.Key, out var seen) || seen != f.Value)
                .Select(f => new UniqueId(context.UidValidity, f.Key))
                .ToList();
            upserts.AddRange(await FetchSummariesAsync(context, changed, cancellationToken).ConfigureAwait(false));
        }

        upserts.AddRange(await FetchSummariesAsync(context, newPage, cancellationToken).ConfigureAwait(false));
        Remember(window, upserts);
        window.RetainOnly(all);

        var uidNext = hasMore ? newPage[^1].Id + 1 : NextUidNext(context.Folder, all, cursor);
        return new SyncResult
        {
            Kind = SyncResultKind.CompleteSnapshot,
            FolderId = context.RequestFolderId,
            Upserts = upserts,
            CompleteIdSet = Keys(context, all),
            NextCursor = new ImapCursor(context.UidValidity, context.ModSeq, uidNext).Format(),
            HasMore = hasMore,
        };
    }

    private async Task<SyncResult> QuickResyncAsync(SyncContext context, ImapCursor cursor, List<UniqueId> vanished, CancellationToken cancellationToken)
    {
        var upserts = new List<MessageSummary>();
        if (context.ModSeq != cursor.HighestModSeq)
        {
            upserts.AddRange(await FetchChangedSinceAsync(context, cursor, cancellationToken).ConfigureAwait(false));
        }

        var candidates = await context.Folder.SearchAsync(
            SearchQuery.Uids(new UniqueIdRange(context.UidValidity, cursor.UidNext, uint.MaxValue)), cancellationToken).ConfigureAwait(false);
        var (newPage, hasMore) = PageNew(candidates.Where(u => u.Id >= cursor.UidNext), context.Limit);
        upserts.AddRange(await FetchSummariesAsync(context, newPage, cancellationToken).ConfigureAwait(false));

        var vanishedIds = vanished.Select(u => u.Id).ToHashSet();
        upserts.RemoveAll(s => ImapMessageId.TryParse(s.Key.ProviderMessageId, out var parsed) && vanishedIds.Contains(parsed.Value.Uid));
        var uidNext = hasMore
            ? newPage[^1].Id + 1
            : Math.Max(Math.Max(context.Folder.UidNext?.Id ?? 0, newPage.Count > 0 ? newPage[^1].Id + 1 : 0), cursor.UidNext);

        return new SyncResult
        {
            Kind = SyncResultKind.Incremental,
            FolderId = context.RequestFolderId,
            Upserts = upserts,
            Removed = [.. vanished.Select(u => Key(context, u.Id))],
            NextCursor = new ImapCursor(context.UidValidity, context.ModSeq, uidNext).Format(),
            HasMore = hasMore,
        };
    }

    private static (List<UniqueId> Page, bool HasMore) PageNew(IEnumerable<UniqueId> newUids, int limit)
    {
        var ordered = newUids.Distinct().OrderBy(u => u.Id).ToList();

        // Oldest first, so the cursor can advance page by page without leaving gaps.
        return ordered.Count > limit ? (ordered.GetRange(0, limit), true) : (ordered, false);
    }

    private static async Task<List<UniqueId>> SearchAllAsync(IMailFolder folder, CancellationToken cancellationToken)
    {
        var uids = await folder.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
        return [.. uids.Distinct().OrderBy(u => u.Id)];
    }

    private static uint NextUidNext(IMailFolder folder, List<UniqueId> ordered, ImapCursor? cursor)
    {
        var fromServer = folder.UidNext?.Id ?? 0;
        var fromMessages = ordered.Count > 0 ? ordered[^1].Id + 1 : 1;
        return Math.Max(Math.Max(fromServer, fromMessages), cursor?.UidNext ?? 1);
    }

    private async Task<List<MessageSummary>> FetchChangedSinceAsync(SyncContext context, ImapCursor cursor, CancellationToken cancellationToken)
    {
        var range = new UniqueIdRange(context.UidValidity, 1, cursor.UidNext - 1);
        var request = CreateFetchRequest(context.Session);
        request.ChangedSince = cursor.HighestModSeq;
        var summaries = await context.Folder.FetchAsync(range, request, cancellationToken).ConfigureAwait(false);
        return [.. summaries.Where(s => s.UniqueId.IsValid && s.UniqueId.Id < cursor.UidNext).Select(s => ToSummary(context, s))];
    }

    private async Task<List<MessageSummary>> FetchSummariesAsync(SyncContext context, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        var result = new List<MessageSummary>(uids.Count);
        foreach (var batch in uids.Chunk(_options.FetchBatchSize))
        {
            var summaries = await context.Folder.FetchAsync(batch, CreateFetchRequest(context.Session), cancellationToken).ConfigureAwait(false);
            result.AddRange(summaries.Where(s => s.UniqueId.IsValid).Select(s => ToSummary(context, s)));
        }

        return result;
    }

    private async Task<Dictionary<uint, MessageFlags>> FetchFlagsAsync(IMailFolder folder, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, MessageFlags>(uids.Count);
        foreach (var batch in uids.Chunk(_options.FetchBatchSize))
        {
            var summaries = await folder.FetchAsync(batch, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags), cancellationToken).ConfigureAwait(false);
            foreach (var summary in summaries.Where(s => s.UniqueId.IsValid))
            {
                result[summary.UniqueId.Id] = NormalizeFlags(summary.Flags);
            }
        }

        return result;
    }

    private FetchRequest CreateFetchRequest(ImapSession session)
    {
        var items = _summaryItems;
        if (session.CondStore)
        {
            items |= MessageSummaryItems.ModSeq;
        }

        return new FetchRequest(items, _options.RuleHeaderNames);
    }

    private MessageSummary ToSummary(SyncContext context, IMessageSummary summary)
    {
        var envelope = summary.Envelope;
        var flags = summary.Flags;
        var received = summary.InternalDate ?? envelope?.Date ?? _time.GetUtcNow();
        return new MessageSummary
        {
            Key = Key(context, summary.UniqueId.Id),
            FolderIds = [context.FolderName],
            Subject = MessageMetadata.CleanSubject(envelope?.Subject),
            From = MessageMetadata.ToMailAddress(envelope?.From),
            To = MessageMetadata.ToMailAddresses(envelope?.To),
            ReceivedUtc = received.ToUniversalTime(),
            SizeBytes = summary.Size,
            SizeIsApproximate = false,
            IsRead = flags is { } f ? f.HasFlag(MessageFlags.Seen) : null,
            IsFlagged = flags is { } g ? g.HasFlag(MessageFlags.Flagged) : null,
            HasAttachments = summary.Body is null ? null : summary.Attachments.Any(),
            InternetMessageId = MessageMetadata.CleanMessageId(envelope?.MessageId),
            Headers = MessageMetadata.SelectHeaders(summary.Headers, _options.RuleHeaderNames),
        };
    }

    private MessageKey Key(SyncContext context, uint uid) =>
        new(AccountId, new ImapMessageId(context.FolderName, context.UidValidity, uid).Format());

    private static string[] Keys(SyncContext context, List<UniqueId> uids) =>
        [.. uids.Select(u => new ImapMessageId(context.FolderName, context.UidValidity, u.Id).Format())];

    private FlagWindow GetFlagWindow(string folderName, uint uidValidity, bool reset)
    {
        if (reset || !_flagWindows.TryGetValue(folderName, out var window) || window.UidValidity != uidValidity)
        {
            window = new FlagWindow(uidValidity);
            _flagWindows[folderName] = window;
        }

        return window;
    }

    private static void Remember(FlagWindow window, IEnumerable<MessageSummary> summaries)
    {
        foreach (var summary in summaries)
        {
            if (ImapMessageId.TryParse(summary.Key.ProviderMessageId, out var id))
            {
                var flags = MessageFlags.None;
                if (summary.IsRead == true)
                {
                    flags |= MessageFlags.Seen;
                }

                if (summary.IsFlagged == true)
                {
                    flags |= MessageFlags.Flagged;
                }

                window.Flags[id.Value.Uid] = flags;
            }
        }
    }

    private static MessageFlags NormalizeFlags(MessageFlags? flags) =>
        (flags ?? MessageFlags.None) & (MessageFlags.Seen | MessageFlags.Flagged);

    private static async Task<IMailFolder> GetFolderAsync(ImapSession session, string? folderId, CancellationToken cancellationToken)
    {
        if (folderId is null)
        {
            return session.Client.Inbox;
        }

        if (!ImapFolderRoles.IsUsableName(folderId))
        {
            throw new MailProviderException(ProviderErrorCategory.NotFound, "The folder does not exist on the server.");
        }

        if (string.Equals(folderId, session.Client.Inbox.FullName, StringComparison.OrdinalIgnoreCase))
        {
            return session.Client.Inbox;
        }

        return await session.Client.GetFolderAsync(folderId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IMailFolder> OpenMessageFolderAsync(ImapSession session, ImapMessageId id, FolderAccess access, CancellationToken cancellationToken)
    {
        var folder = await GetFolderAsync(session, id.FolderFullName, cancellationToken).ConfigureAwait(false);
        await folder.OpenAsync(access, cancellationToken).ConfigureAwait(false);
        if (folder.UidValidity != id.UidValidity)
        {
            throw new MailProviderException(ProviderErrorCategory.NotFound, "The folder changed on the server; a rescan is required.");
        }

        return folder;
    }

    private ImapMessageId ParseOwnKey(MessageKey key)
    {
        if (key.AccountId != AccountId)
        {
            throw new ArgumentException("The message belongs to a different account.", nameof(key));
        }

        return ImapMessageId.TryParse(key.ProviderMessageId, out var id)
            ? id.Value
            : throw new MailProviderException(ProviderErrorCategory.NotFound, "The message identifier is not valid for this account.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    // ---------------------------------------------------------------- operations

    private async Task ExecuteGroupAsync(ImapSession session, ImapOperation operation, ImapOperation.Group group, CancellationToken cancellationToken)
    {
        var kind = operation.Request.Kind;
        IMailFolder source;
        IMailFolder? target;
        List<UniqueId> existing;

        // Phase 1 (nothing sent that changes state): resolve folders, re-check UIDVALIDITY, find which UIDs exist.
        try
        {
            source = await GetFolderAsync(session, group.FolderFullName, cancellationToken).ConfigureAwait(false);
            var targetName = ResolveTargetName(session, operation, group, source);
            if (targetName is null)
            {
                return;
            }

            target = targetName.Length == 0 ? null : await GetFolderAsync(session, targetName, cancellationToken).ConfigureAwait(false);
            await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            if (source.UidValidity != group.UidValidity)
            {
                operation.Fail(group.Keys, ImapOperation.FolderChanged, "The folder changed on the server; a rescan is required.");
                return;
            }

            var requested = group.Uids.Select(uid => new UniqueId(group.UidValidity, uid)).ToList();
            var found = await source.SearchAsync(SearchQuery.Uids(requested), cancellationToken).ConfigureAwait(false);
            var foundIds = found.Select(u => u.Id).ToHashSet();
            operation.Fail(group.KeysFor(group.Uids.Where(u => !foundIds.Contains(u))), nameof(ProviderErrorCategory.NotFound), "The message no longer exists on the server.");
            existing = [.. requested.Where(u => foundIds.Contains(u.Id))];
        }
        catch (OperationCanceledException)
        {
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ProviderErrors.IsConnectionLoss(ex))
            {
                await ResetSessionAsync(quit: false).ConfigureAwait(false);
            }

            var mapped = ProviderErrors.Map(ex);
            operation.Fail(group.Keys, mapped.Category, mapped.Message);
            return;
        }

        if (existing.Count == 0)
        {
            return;
        }

        // Phase 2: the state-changing command(s). From here on a lost connection means "unknown outcome".
        switch (kind)
        {
            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                await StoreFlagsAsync(source, operation, group, existing, kind, cancellationToken).ConfigureAwait(false);
                break;

            case MessageOperationKind.DeletePermanently:
                await DeletePermanentlyAsync(session, source, operation, group, existing, cancellationToken).ConfigureAwait(false);
                break;

            default:
                await MoveAsync(session, source, target!, operation, group, existing, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Target folder full name; empty for operations without target; null when the group was already decided.</summary>
    private static string? ResolveTargetName(ImapSession session, ImapOperation operation, ImapOperation.Group group, IMailFolder source)
    {
        var kind = operation.Request.Kind;
        string? target;
        switch (kind)
        {
            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
            case MessageOperationKind.DeletePermanently:
                return string.Empty;

            case MessageOperationKind.MoveToTrash:
                target = session.Roles.GetValueOrDefault(FolderRole.Trash);
                break;

            case MessageOperationKind.RestoreFromTrash:
                if (!session.Roles.TryGetValue(FolderRole.Trash, out var trash) || !string.Equals(trash, source.FullName, StringComparison.Ordinal))
                {
                    operation.Fail(group.Keys, ImapOperation.NotInTrash, "The message is not in the Trash folder.");
                    return null;
                }

                target = session.Roles.GetValueOrDefault(FolderRole.Inbox);
                break;

            case MessageOperationKind.Archive:
                target = ArchiveFolder(session);
                break;

            case MessageOperationKind.ReportSpam:
                target = session.Roles.GetValueOrDefault(FolderRole.Junk);
                break;

            case MessageOperationKind.MoveToFolder:
                target = operation.Request.TargetFolderId;
                if (string.IsNullOrEmpty(target) || !ImapFolderRoles.IsUsableName(target))
                {
                    operation.Reject(group.Keys, ImapOperation.TargetFolderMissing, "No valid target folder was given.");
                    return null;
                }

                break;

            default:
                operation.Reject(group.Keys, ImapOperation.CapabilityMissing, "The operation is not supported.");
                return null;
        }

        if (target is null)
        {
            operation.Reject(group.Keys, ImapOperation.CapabilityMissing, "The required folder is not known for this account.");
            return null;
        }

        if (string.Equals(target, source.FullName, StringComparison.Ordinal))
        {
            operation.Fail(group.Keys, ImapOperation.AlreadyInTarget, "The message is already in the target folder.");
            return null;
        }

        return target;
    }

    private async Task StoreFlagsAsync(IMailFolder source, ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, MessageOperationKind kind, CancellationToken cancellationToken)
    {
        var (action, flag) = kind switch
        {
            MessageOperationKind.MarkRead => (StoreAction.Add, MessageFlags.Seen),
            MessageOperationKind.MarkUnread => (StoreAction.Remove, MessageFlags.Seen),
            MessageOperationKind.Flag => (StoreAction.Add, MessageFlags.Flagged),
            _ => (StoreAction.Remove, MessageFlags.Flagged),
        };

        await RunWriteAsync(operation, group, uids, async () =>
        {
            var notUpdated = await source.StoreAsync(uids, new StoreFlagsRequest(action, flag) { Silent = true }, cancellationToken).ConfigureAwait(false);
            var notUpdatedIds = notUpdated.Select(u => u.Id).ToHashSet();
            operation.Fail(group.KeysFor(notUpdatedIds), nameof(ProviderErrorCategory.Protocol), "The server did not update the message.");
            operation.Confirm(group.KeysFor(uids.Select(u => u.Id).Where(id => !notUpdatedIds.Contains(id))));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task MoveAsync(ImapSession session, IMailFolder source, IMailFolder target, ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        if (session.Move)
        {
            await RunWriteAsync(operation, group, uids, async () =>
            {
                try
                {
                    // UID MOVE (RFC 6851): atomic.
                    var map = await source.MoveToAsync(uids, new MoveRequest(target), cancellationToken).ConfigureAwait(false);
                    ConfirmMapped(operation, group, uids, map);
                }
                catch (ImapCommandException ex) when (ex.Response == ImapCommandResponse.Bad)
                {
                    // A server that advertises (or implies) MOVE but rejects it as unknown: stop using MOVE for this
                    // session and never fall back to an unrequested plain EXPUNGE.
                    session.Move = false;
                    UpdateCapabilities(session);
                    LogExtensionRejected(_logger, AccountId, "MOVE");
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!session.UidPlus)
        {
            operation.Reject(group.KeysFor(uids.Select(u => u.Id)), ImapOperation.CapabilityMissing, "The server supports neither MOVE nor UIDPLUS; messages are not moved.");
            return;
        }

        // UIDPLUS without MOVE (imap-pop3.md §5.6): UID COPY -> verify COPYUID -> \Deleted -> UID EXPUNGE of exactly those UIDs.
        UniqueIdMap copyMap;
        try
        {
            copyMap = await source.CopyToAsync(uids, target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await HandleWriteFailureAsync(operation, group, uids, ex, "The copy to the target folder failed.").ConfigureAwait(false);
            return;
        }

        var copied = uids.Where(u => copyMap.Source.Contains(u)).ToList();
        operation.Fail(group.KeysFor(uids.Where(u => !copyMap.Source.Contains(u)).Select(u => u.Id)), ImapOperation.NotCopied,
            "The server did not confirm the copy; the message was left in place.");
        if (copied.Count == 0)
        {
            return;
        }

        await RunWriteAsync(operation, group, copied, async () =>
        {
            try
            {
                await source.StoreAsync(copied, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, cancellationToken).ConfigureAwait(false);
                await ExpungeExactlyAsync(session, source, copied, cancellationToken).ConfigureAwait(false);
            }
            catch (ImapCommandException)
            {
                await TryClearDeletedAsync(source, copied, cancellationToken).ConfigureAwait(false);
                throw;
            }

            operation.Confirm(group.KeysFor(copied.Select(u => u.Id)));
        }, cancellationToken, "The message was copied to the target folder but could not be removed from its original folder.").ConfigureAwait(false);
    }

    private async Task DeletePermanentlyAsync(ImapSession session, IMailFolder source, ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        if (!session.UidPlus || session.IsGmail)
        {
            operation.Reject(group.KeysFor(uids.Select(u => u.Id)), ImapOperation.CapabilityMissing, "Permanent deletion is not available on this server.");
            return;
        }

        await RunWriteAsync(operation, group, uids, async () =>
        {
            try
            {
                await source.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, cancellationToken).ConfigureAwait(false);
                await ExpungeExactlyAsync(session, source, uids, cancellationToken).ConfigureAwait(false);
            }
            catch (ImapCommandException)
            {
                await TryClearDeletedAsync(source, uids, cancellationToken).ConfigureAwait(false);
                throw;
            }

            operation.Confirm(group.KeysFor(uids.Select(u => u.Id)));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>UID EXPUNGE (RFC 4315) of exactly <paramref name="uids"/>; only called when UIDPLUS is available.</summary>
    private async Task ExpungeExactlyAsync(ImapSession session, IMailFolder source, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        if (!session.Client.Capabilities.Contains(ImapCapability.UidPlus))
        {
            // MailKit would emulate a subset expunge, which is racy (imap-pop3.md §5.6). Never.
            throw new MailProviderException(ProviderErrorCategory.NotSupported, "The server does not support UID EXPUNGE.");
        }

        try
        {
            await source.ExpungeAsync(uids, cancellationToken).ConfigureAwait(false);
        }
        catch (ImapCommandException ex) when (ex.Response == ImapCommandResponse.Bad)
        {
            session.UidPlus = false;
            UpdateCapabilities(session);
            LogExtensionRejected(_logger, AccountId, "UID EXPUNGE");
            throw;
        }
    }

    private async Task TryClearDeletedAsync(IMailFolder source, List<UniqueId> uids, CancellationToken cancellationToken)
    {
        try
        {
            await source.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Remove, MessageFlags.Deleted) { Silent = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ImapCommandException or IOException or ImapProtocolException)
        {
            // The message stays marked \Deleted; the outcome is reported as failed/ambiguous anyway.
            LogRollbackFailed(_logger, AccountId, ex);
        }
    }

    private static void ConfirmMapped(ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, UniqueIdMap map)
    {
        if (map.Source.Count == 0)
        {
            // MOVE without UIDPLUS returns no COPYUID; the tagged OK covers every existing UID.
            operation.Confirm(group.KeysFor(uids.Select(u => u.Id)));
            return;
        }

        var moved = map.Source.Select(u => u.Id).ToHashSet();
        operation.Confirm(group.KeysFor(uids.Select(u => u.Id).Where(moved.Contains)));
        operation.Fail(group.KeysFor(uids.Select(u => u.Id).Where(id => !moved.Contains(id))), nameof(ProviderErrorCategory.NotFound),
            "The server did not move the message.");
    }

    private async Task RunWriteAsync(ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, Func<Task> write, CancellationToken cancellationToken, string? partialDetail = null)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The command may have reached the server; the connection is unusable.
            operation.Ambiguous(group.KeysFor(uids.Select(u => u.Id)), "The operation was cancelled after it was sent.");
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await HandleWriteFailureAsync(operation, group, uids, ex, partialDetail).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task HandleWriteFailureAsync(ImapOperation operation, ImapOperation.Group group, List<UniqueId> uids, Exception exception, string? partialDetail)
    {
        var keys = group.KeysFor(uids.Select(u => u.Id));
        if (ProviderErrors.IsConnectionLoss(exception))
        {
            // Sent, but no response: the server may or may not have applied it. Never retried automatically.
            await ResetSessionAsync(quit: false).ConfigureAwait(false);
            operation.Ambiguous(keys, "The connection was lost after the command was sent; the result is unknown.");
            return;
        }

        var mapped = ProviderErrors.Map(exception);
        operation.Fail(keys, mapped.Category, partialDetail is null ? mapped.Message : partialDetail + " " + mapped.Message);
    }

    // ---------------------------------------------------------------- push (IDLE)

    private async Task<bool> WaitForChangesCoreAsync(string? folderId, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        IMailFolder folder;
        try
        {
            folder = await EnsureIdleFolderAsync(folderId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ResetIdleAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ResetIdleAsync().ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }

        var client = _idleClient!;
        if (!client.Capabilities.Contains(ImapCapability.Idle))
        {
            return false;
        }

        try
        {
            // Changes that arrived while no IDLE was running are delivered with the next command.
            await client.NoOpAsync(cancellationToken).ConfigureAwait(false);
            if (_idleBaselineCount is { } baseline && folder.Count != baseline)
            {
                _idleBaselineCount = folder.Count;
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            await ResetIdleAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ResetIdleAsync().ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }

        // IDLE is re-issued at least every refresh interval (RFC 2177), and each round is bounded by its own watchdog
        // (round length + grace, imap-pop3.md §5.4): a connection that silently died is noticed within one refresh
        // interval plus the grace, not only when the caller's maxWait ends.
        var deadline = _time.GetUtcNow() + maxWait;
        var refresh = _options.EffectiveIdleRefreshInterval;
        while (true)
        {
            var remaining = deadline - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                _idleBaselineCount = folder.Count;
                return false;
            }

            var round = remaining < refresh ? remaining : refresh;
            var countBefore = folder.Count;
            var changed = await IdleRoundAsync(client, round, cancellationToken).ConfigureAwait(false);

            // A change announced in the response to DONE ends the round without completing the wait.
            if (changed || folder.Count != countBefore)
            {
                _idleBaselineCount = folder.Count;
                LogIdleChanges(_logger, AccountId);
                return true;
            }
        }
    }

    /// <summary>One IDLE command of at most <paramref name="round"/>; true when the server reported a change.</summary>
    private async Task<bool> IdleRoundAsync(ImapClient client, TimeSpan round, CancellationToken cancellationToken)
    {
        using var roundSource = new CancellationTokenSource(round, _time);
        using var waitSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, roundSource.Token);
        using var watchdogSource = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelled.TrySetResult());

        // MailKit's own refresh never triggers inside a round: the round ends (DONE) at the latest at the refresh interval.
        var session = client.CreateIdleSession(new ImapIdleOptions { RefreshInterval = _options.EffectiveIdleRefreshInterval });
        var waitTask = session.WaitForChangesAsync(waitSource.Token);
        var watchdog = Task.Delay(round + _options.IdleWatchdogGrace, _time, watchdogSource.Token);
        LogIdleStarted(_logger, AccountId, round);

        var first = await Task.WhenAny(waitTask, watchdog, cancelled.Task).ConfigureAwait(false);
        if (first == cancelled.Task)
        {
            // Cancelling ends IDLE gracefully (DONE); a server that never answers is disconnected after a grace period.
            var finished = await Task.WhenAny(waitTask, Task.Delay(CancelGrace, _time, watchdogSource.Token)).ConfigureAwait(false);
            if (finished != waitTask)
            {
                await ResetIdleAsync().ConfigureAwait(false);
            }
        }
        else if (first == watchdog)
        {
            // No response although the round should have ended: the connection is dead (imap-pop3.md §5.4).
            LogIdleWatchdog(_logger, AccountId);
            await ResetIdleAsync().ConfigureAwait(false);
        }

        await watchdogSource.CancelAsync().ConfigureAwait(false);
        if (!waitTask.IsCompleted)
        {
            // The connection was discarded underneath the wait. MailKit normally fails the wait at once, but its
            // completion is not guaranteed once the client is disposed, so it is never awaited without a bound.
            var ended = await Task.WhenAny(waitTask, Task.Delay(CancelGrace, _time, CancellationToken.None)).ConfigureAwait(false);
            if (ended != waitTask)
            {
                _ = waitTask.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                cancellationToken.ThrowIfCancellationRequested();
                throw new MailProviderException(ProviderErrorCategory.Network, "The push connection stopped responding.");
            }
        }

        try
        {
            await waitTask.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && roundSource.IsCancellationRequested && first != watchdog)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            if (first == watchdog)
            {
                throw new MailProviderException(ProviderErrorCategory.Network, "The push connection stopped responding.");
            }

            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ResetIdleAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw first == watchdog
                ? new MailProviderException(ProviderErrorCategory.Network, "The push connection stopped responding.", ex)
                : ProviderErrors.Map(ex);
        }
    }

    private async Task<IMailFolder> EnsureIdleFolderAsync(string? folderId, CancellationToken cancellationToken)
    {
        if (_idleClient is not { IsConnected: true, IsAuthenticated: true })
        {
            await ResetIdleAsync().ConfigureAwait(false);
            _idleClient = await OpenClientAsync(cancellationToken).ConfigureAwait(false);
        }

        var client = _idleClient;
        IMailFolder folder;
        if (folderId is null || string.Equals(folderId, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase))
        {
            folder = client.Inbox;
        }
        else
        {
            if (!ImapFolderRoles.IsUsableName(folderId))
            {
                throw new MailProviderException(ProviderErrorCategory.NotFound, "The folder does not exist on the server.");
            }

            folder = await client.GetFolderAsync(folderId, cancellationToken).ConfigureAwait(false);
        }

        if (!ReferenceEquals(folder, _idleFolder) || !folder.IsOpen)
        {
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            _idleFolder = folder;
            _idleBaselineCount = null;
        }

        return folder;
    }

    private async Task ResetIdleAsync()
    {
        var client = _idleClient;
        _idleClient = null;
        _idleFolder = null;
        _idleBaselineCount = null;
        if (client is not null)
        {
            await DiscardClientAsync(client).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- nested types

    private sealed class ImapSession
    {
        public ImapSession(ImapClient client)
        {
            Client = client;
            Move = client.Capabilities.Contains(ImapCapability.Move);
            UidPlus = client.Capabilities.Contains(ImapCapability.UidPlus);
            CondStore = client.Capabilities.Contains(ImapCapability.CondStore);
            IsGmail = client.Capabilities.Contains(ImapCapability.GMailExt1);
        }

        public ImapClient Client { get; }

        public bool Move { get; set; }

        public bool UidPlus { get; set; }

        public bool CondStore { get; }

        public bool QuickResyncEnabled { get; set; }

        public bool IsGmail { get; }

        public Dictionary<FolderRole, string> Roles { get; set; } = [];
    }

    private sealed record SyncContext(
        ImapSession Session,
        IMailFolder Folder,
        string FolderName,
        uint UidValidity,
        ulong ModSeq,
        int Limit,
        string? RequestFolderId);

    /// <summary>Flags seen by this instance per folder (provider-contract.md §4.5), used without CONDSTORE.</summary>
    private sealed class FlagWindow(uint uidValidity)
    {
        public uint UidValidity { get; } = uidValidity;

        public Dictionary<uint, MessageFlags> Flags { get; } = [];

        public void RetainOnly(List<UniqueId> present)
        {
            var keep = present.Select(u => u.Id).ToHashSet();
            foreach (var uid in Flags.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                Flags.Remove(uid);
            }
        }
    }

    // ---------------------------------------------------------------- logging

    [LoggerMessage(Level = LogLevel.Information, Message = "IMAP account {AccountId}: session established; server capabilities [{ServerCapabilities}], provider capabilities {Capabilities}, folder roles [{Roles}].")]
    private static partial void LogSessionEstablished(ILogger logger, AccountId accountId, string serverCapabilities, ProviderCapabilities capabilities, string roles);

    [LoggerMessage(Level = LogLevel.Information, Message = "IMAP account {AccountId}: synchronization step {Kind}: {Upserts} upserts, {Removed} removed, {Total} total, more pending: {HasMore}, took {Duration}.")]
    private static partial void LogSyncCompleted(ILogger logger, AccountId accountId, SyncResultKind kind, int upserts, int removed, int? total, bool hasMore, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IMAP account {AccountId}: UIDVALIDITY changed from {Old} to {New}; a full resynchronization follows.")]
    private static partial void LogUidValidityChanged(ILogger logger, AccountId accountId, uint old, uint @new);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IMAP account {AccountId}: the stored synchronization cursor is unreadable; a full resynchronization follows.")]
    private static partial void LogCursorUnparsable(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "IMAP account {AccountId}: connection lost; reconnecting (attempt {Attempt}).")]
    private static partial void LogReconnecting(ILogger logger, AccountId accountId, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "IMAP account {AccountId}: LOGOUT failed.")]
    private static partial void LogLogoutFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "IMAP account {AccountId}: operation {OperationId} ({Kind}) rejected locally.")]
    private static partial void LogOperationRejected(ILogger logger, AccountId accountId, Guid operationId, MessageOperationKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "IMAP account {AccountId}: operation {OperationId} ({Kind}): {Confirmed} confirmed, {Failed} failed, {Ambiguous} ambiguous.")]
    private static partial void LogOperationFinished(ILogger logger, AccountId accountId, Guid operationId, MessageOperationKind kind, int confirmed, int failed, int ambiguous);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IMAP account {AccountId}: the server rejected {Extension} as unknown; it is no longer used in this session.")]
    private static partial void LogExtensionRejected(ILogger logger, AccountId accountId, string extension);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IMAP account {AccountId}: could not remove the Deleted flag after a failed operation.")]
    private static partial void LogRollbackFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "IMAP account {AccountId}: waiting for push notifications (IDLE) for up to {MaxWait}.")]
    private static partial void LogIdleStarted(ILogger logger, AccountId accountId, TimeSpan maxWait);

    [LoggerMessage(Level = LogLevel.Debug, Message = "IMAP account {AccountId}: the server reported changes during IDLE.")]
    private static partial void LogIdleChanges(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IMAP account {AccountId}: the push connection did not respond in time and was closed.")]
    private static partial void LogIdleWatchdog(ILogger logger, AccountId accountId);
}
