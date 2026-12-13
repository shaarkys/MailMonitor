using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Pop3;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Providers.MailKit.Internal;
using Microsoft.Extensions.Logging;
using MimeKit;
using MailFolder = MailMonitor.Core.Messages.MailFolder;
using MessageSummary = MailMonitor.Core.Messages.MessageSummary;

namespace MailMonitor.Providers.MailKit.Pop3;

/// <summary>
/// POP3 provider (docs/providers/imap-pop3.md §6, provider-contract.md, capabilities.md §3).
/// <list type="bullet">
/// <item>Every call uses a fresh session (message numbers are valid for one session only, RFC 1939 §5); calls are
/// serialized because a maildrop allows one session at a time.</item>
/// <item>Identity is the UIDL value. Each synchronization is a <see cref="SyncResultKind.CompleteSnapshot"/> of the
/// UIDL list; headers are read with <c>TOP n 0</c> (bounded by <see cref="MailKitProviderOptions.Pop3HeaderMaxBytes"/>),
/// or, without TOP, with a size-limited <c>RETR</c> that is never used when the server advertises <c>EXPIRE 0</c>. A
/// message whose header block exceeds the limit is listed with UIDL and size only.</item>
/// <item>Deletion maps UIDLs to message numbers with a fresh UIDL in the deleting session, sends one <c>DELE</c> per
/// message, ends with <c>QUIT</c> and verifies the result in a new session. Confirmed only after verification.</item>
/// <item>Sessions that issued <c>RETR</c> end without <c>QUIT</c>, so a server that deletes retrieved messages on
/// UPDATE never enters that state; other sessions end with <c>QUIT</c> (nothing is marked for deletion there).</item>
/// </list>
/// Servers without UIDL: messages are keyed by a SHA-256 hash of their header block (<c>"hdr:..."</c>), deletion is not
/// offered, and header/raw retrieval by key is not supported (docs/providers/imap-pop3.md, status section).
/// </summary>
public sealed partial class Pop3MailProvider : IMailProvider
{
    /// <summary>Identifier of the single implicit POP3 folder.</summary>
    public const string InboxFolderId = "INBOX";

    /// <summary>Prefix of keys derived from the header block on servers without UIDL (such servers never produce UIDL keys).</summary>
    internal const string HeaderHashKeyPrefix = "hdr:";

    internal const int MaxUidLength = 70;

    /// <summary>Prefix of the acknowledgement cursor (provider-contract.md §4.5); the rest identifies this instance and listing.</summary>
    internal const string AcknowledgementCursorPrefix = "pop3-ack:";

    /// <summary>
    /// How often one synchronization call re-runs its listing in a fresh session after a header block exceeded its size
    /// limit (the transfer was cut off, so the session is unusable). Each re-run lists that message without headers, so
    /// the bound only matters for a server that sends oversized header blocks for many new messages at once.
    /// </summary>
    internal const int MaxHeaderLimitRetries = 3;

    private static readonly string[] GmailPopHosts = ["pop.gmail.com", "pop.googlemail.com"];

    private readonly ProviderContext _context;
    private readonly AccountSettings _account;
    private readonly MailKitProviderOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Summaries already reported in this process (provider-contract.md §4.5), and UIDLs deliberately not listed because
    // they were older than the initial-listing limit.
    private readonly Dictionary<string, MessageSummary> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _skipped = new(StringComparer.Ordinal);

    // Messages whose header block exceeded the size limit (TOP longer than Pop3HeaderMaxBytes, or a RETR fallback that
    // sent more than announced): listed without headers from then on. Keyed by UIDL; on servers without UIDL by
    // (message number, LIST size), the best available identity before the headers are read. Pruned on every listing.
    private readonly HashSet<string> _oversizedHeaders = new(StringComparer.Ordinal);
    private readonly HashSet<(int Index, long Size)> _oversizedHeadersWithoutUid = [];
    private bool _headerLimitHitInListing;

    // Summaries reported but not yet confirmed as applied: they are reported again until a request carries the cursor
    // returned with them (the coordinator persists a cursor only in the transaction that applied its changes), so a
    // listing whose application failed is never lost for the rest of the process (provider-contract.md §4.2, §4.5).
    private readonly Dictionary<string, MessageSummary> _unacknowledged = new(StringComparer.Ordinal);
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private long _listingGeneration;
    private string? _issuedCursor;
    private bool _retrFallbackDisabled;
    private bool _initialDone;
    private bool? _topSupported;
    private bool _noUidlWarned;
    private long _capabilities;
    private volatile bool _disposed;

    internal Pop3MailProvider(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _account = context.Account;
        _options = context.Options;
        _logger = context.Logger;
        AccountId = _account.Id;
        _capabilities = (long)ExpectedCapabilities(_account);
    }

    public AccountId AccountId { get; }

    public ProviderCapabilities Capabilities => (ProviderCapabilities)Interlocked.Read(ref _capabilities);

    /// <summary>Pre-connection estimate: a server with UIDL and TOP (capabilities.md §3).</summary>
    internal static ProviderCapabilities ExpectedCapabilities(AccountSettings account)
    {
        var capabilities = ProviderCapabilities.ExactSize | ProviderCapabilities.RawMime | ProviderCapabilities.HeadersOnlyRetrieval;
        return IsGmailPop(account) ? capabilities : capabilities | ProviderCapabilities.PermanentDelete;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await OpenSessionAsync(cancellationToken).ConfigureAwait(false);
            await session.EndAsync().ConfigureAwait(false);
            return new ConnectionTestResult(true, Capabilities);
        }
        catch (MailProviderException ex)
        {
            return new ConnectionTestResult(false, Capabilities, ex.Category, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>POP3 sessions are never kept open between calls, so there is nothing to close (and nothing is committed).</summary>
    public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<MailFolder>> GetFoldersAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<MailFolder>>([new MailFolder(InboxFolderId, "Inbox", FolderRole.Inbox, FolderKind.Folder)]);
    }

    public async Task<SyncResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();
        if (request.FolderId is not null && !string.Equals(request.FolderId, InboxFolderId, StringComparison.OrdinalIgnoreCase))
        {
            throw new MailProviderException(ProviderErrorCategory.NotFound, "POP3 accounts have only the inbox folder.");
        }

        var stopwatch = Stopwatch.StartNew();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                _headerLimitHitInListing = false;
                try
                {
                    var result = await RunSessionAsync((session, ct) => SynchronizeCoreAsync(session, request, ct), cancellationToken).ConfigureAwait(false);
                    LogSyncCompleted(_logger, AccountId, result.Kind, result.Upserts.Count, result.CompleteIdSet?.Count, stopwatch.Elapsed);
                    return result;
                }
                catch (MailProviderException ex) when (ex.Category == ProviderErrorCategory.LimitExceeded && _headerLimitHitInListing
                    && attempt < MaxHeaderLimitRetries && _lastLoginDelay <= TimeSpan.Zero)
                {
                    // The oversized message is remembered and listed without headers in the new session. With LOGIN-DELAY
                    // an immediate second login is not allowed: the error is reported and the next poll lists it.
                    LogHeaderLimitRetry(_logger, AccountId, attempt + 1);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetHeadersAsync(MessageKey key, CancellationToken cancellationToken)
    {
        var uid = ParseOwnKey(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunSessionAsync<IReadOnlyList<KeyValuePair<string, string>>>(async (session, ct) =>
            {
                var index = await FindIndexAsync(session, uid, ct).ConfigureAwait(false);
                var headers = await ReadHeadersAsync(session, index, size: null, ct).ConfigureAwait(false)
                    ?? throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The server cannot send headers separately and the message is too large to download for them.");
                return headers.Headers is null
                    ? throw new MailProviderException(ProviderErrorCategory.Protocol, "The message headers are malformed and cannot be shown.")
                    : [.. headers.Headers.Select(h => new KeyValuePair<string, string>(h.Field, h.Value))];
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DownloadRawMessageAsync(MessageKey key, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var uid = ParseOwnKey(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var content = await RunSessionAsync(async (session, ct) =>
            {
                if (session.ExpiresOnRetrieve)
                {
                    throw new MailProviderException(ProviderErrorCategory.NotSupported, "The server deletes messages after they are downloaded (EXPIRE 0), so the message is not downloaded.");
                }

                var index = await FindIndexAsync(session, uid, ct).ConfigureAwait(false);
                var size = await session.Client.GetMessageSizeAsync(index, ct).ConfigureAwait(false);
                if (size > maxBytes)
                {
                    throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The message exceeds the configured download size limit.");
                }

                return await RetrieveBoundedAsync(session, index, maxBytes, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

            content.Position = 0;
            await content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MessageOperationResult> ExecuteAsync(MessageOperationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);
        ThrowIfDisposed();

        var operation = new OperationTracker(request);
        if (operation.RejectAllIfInvalid(AccountId, _account.AccessMode, Capabilities))
        {
            LogOperationRejected(_logger, AccountId, request.OperationId, request.Kind);
            return operation.ToResult();
        }

        operation.Fail(operation.PendingKeys.Where(k => !IsValidUid(k.ProviderMessageId)).ToList(), OperationTracker.InvalidKey, "The message identifier is not valid for this account.");
        if (!operation.HasPending)
        {
            return operation.ToResult();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DeleteAsync(operation, cancellationToken).ConfigureAwait(false);
            var result = operation.ToResult();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var confirmed = result.Outcomes.Count(o => o.State == OperationState.Confirmed);
                var failed = result.Outcomes.Count(o => o.State == OperationState.Failed);
                var other = result.Outcomes.Count - confirmed - failed;
                LogOperationFinished(_logger, AccountId, request.OperationId, request.Kind, confirmed, failed, other);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        // No connection outlives a call; a running call finishes with its own session.
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- synchronization

    private async Task<SyncResult> SynchronizeCoreAsync(Pop3Session session, SyncRequest request, CancellationToken cancellationToken)
    {
        if (_issuedCursor is not null && string.Equals(request.Cursor, _issuedCursor, StringComparison.Ordinal))
        {
            // The previous listing was applied together with its cursor.
            _unacknowledged.Clear();
        }

        var client = session.Client;
        var count = client.Count;
        var sizes = count > 0 ? await client.GetMessageSizesAsync(cancellationToken).ConfigureAwait(false) : [];
        var limit = Math.Max(1, request.InitialMessageLimit);

        if (!session.SupportsUids)
        {
            return await SynchronizeWithoutUidsAsync(session, sizes, limit, request.FolderId, cancellationToken).ConfigureAwait(false);
        }

        var uids = count > 0 ? await client.GetMessageUidsAsync(cancellationToken).ConfigureAwait(false) : [];
        var complete = uids.Count == sizes.Count;
        var indexByUid = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < uids.Count; i++)
        {
            var uid = uids[i];
            if (!IsValidUid(uid))
            {
                complete = false;
                continue;
            }

            if (!indexByUid.TryAdd(uid, i))
            {
                duplicates.Add(uid);
            }
        }

        if (duplicates.Count > 0)
        {
            // A server bug: such messages have no unique identity, so they are neither listed nor deletable.
            LogDuplicateUids(_logger, AccountId, duplicates.Count);
            foreach (var duplicate in duplicates)
            {
                indexByUid.Remove(duplicate);
            }

            complete = false;
        }

        // Newest messages have the highest message numbers.
        var newUids = indexByUid
            .Where(p => !_known.ContainsKey(p.Key) && !_skipped.Contains(p.Key))
            .OrderByDescending(p => p.Value)
            .ToList();
        var toFetch = newUids.Take(limit).ToList();

        // Nothing is remembered until every header of this listing was read: a failure part-way (connection drop,
        // timeout) leaves the state unchanged, so the next listing fetches the same messages again.
        var fetched = new List<MessageSummary>(toFetch.Count);
        foreach (var (uid, index) in toFetch.OrderBy(p => p.Value))
        {
            var size = index < sizes.Count ? sizes[index] : (long?)null;
            HeaderBlock? headers = null;
            if (!_oversizedHeaders.Contains(uid))
            {
                try
                {
                    headers = await ReadHeadersAsync(session, index, size, cancellationToken).ConfigureAwait(false);
                }
                catch (MailProviderException ex) when (ex.Category == ProviderErrorCategory.LimitExceeded)
                {
                    // The transfer was cut off and the session is unusable: remember the message, fail this listing.
                    _oversizedHeaders.Add(uid);
                    _headerLimitHitInListing = true;
                    LogHeaderBlockTooLarge(_logger, AccountId);
                    throw;
                }
            }

            fetched.Add(ToSummary(new MessageKey(AccountId, uid), headers?.Headers, size));
        }

        if (!_initialDone)
        {
            _skipped.UnionWith(newUids.Skip(limit).Select(p => p.Key));
        }

        _initialDone = true;
        _skipped.IntersectWith(indexByUid.Keys);
        _oversizedHeaders.IntersectWith(indexByUid.Keys);
        var upserts = Remember(fetched, indexByUid.ContainsKey);
        return new SyncResult
        {
            // The UIDL list is the complete identity set of the maildrop even when headers were read only for some.
            Kind = complete ? SyncResultKind.CompleteSnapshot : SyncResultKind.Partial,
            FolderId = request.FolderId,
            Upserts = upserts,
            CompleteIdSet = complete ? [.. indexByUid.Keys] : null,
            NextCursor = IssueCursor(),
        };
    }

    /// <summary>
    /// Commits a successful listing: records the new summaries as known and unacknowledged, forgets messages no longer
    /// on the server, and returns the new summaries plus every earlier unacknowledged one that is still present.
    /// </summary>
    private List<MessageSummary> Remember(List<MessageSummary> fetched, Func<string, bool> stillPresent)
    {
        foreach (var gone in _known.Keys.Where(k => !stillPresent(k)).ToList())
        {
            _known.Remove(gone);
        }

        foreach (var gone in _unacknowledged.Keys.Where(k => !stillPresent(k)).ToList())
        {
            _unacknowledged.Remove(gone);
        }

        var upserts = new List<MessageSummary>(fetched.Count + _unacknowledged.Count);
        var fetchedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var summary in fetched)
        {
            _known[summary.Key.ProviderMessageId] = summary;
            fetchedIds.Add(summary.Key.ProviderMessageId);
        }

        upserts.AddRange(_unacknowledged.Where(p => !fetchedIds.Contains(p.Key)).Select(p => p.Value));
        upserts.AddRange(fetched);
        foreach (var summary in fetched)
        {
            _unacknowledged[summary.Key.ProviderMessageId] = summary;
        }

        return upserts;
    }

    private string IssueCursor()
    {
        _listingGeneration++;
        _issuedCursor = string.Create(CultureInfo.InvariantCulture, $"{AcknowledgementCursorPrefix}{_instanceId}:{_listingGeneration}");
        return _issuedCursor;
    }

    private async Task<SyncResult> SynchronizeWithoutUidsAsync(Pop3Session session, IList<long> sizes, int limit, string? folderId, CancellationToken cancellationToken)
    {
        if (!_noUidlWarned)
        {
            _noUidlWarned = true;
            LogNoUidl(_logger, AccountId);
        }

        // Without UIDL the only stable identity is the message itself: the SHA-256 of its header block. Headers must be
        // read for every listed message on every poll, so the listing is bounded by the limit.
        var complete = sizes.Count <= limit;
        var fetched = new List<MessageSummary>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var listed = new HashSet<(int Index, long Size)>();
        for (var index = Math.Max(0, sizes.Count - limit); index < sizes.Count; index++)
        {
            var position = (index, sizes[index]);
            listed.Add(position);
            if (_oversizedHeadersWithoutUid.Contains(position))
            {
                // Without UIDL the key is derived from the headers, so such a message cannot be listed at all.
                complete = false;
                continue;
            }

            HeaderBlock? headers;
            try
            {
                headers = await ReadHeadersAsync(session, index, sizes[index], cancellationToken).ConfigureAwait(false);
            }
            catch (MailProviderException ex) when (ex.Category == ProviderErrorCategory.LimitExceeded)
            {
                _oversizedHeadersWithoutUid.Add(position);
                _headerLimitHitInListing = true;
                LogHeaderBlockTooLarge(_logger, AccountId);
                throw;
            }

            if (headers is null)
            {
                complete = false;
                continue;
            }

            var id = HeaderHashKeyPrefix + Convert.ToHexStringLower(headers.Hash);
            for (var n = 2; !ids.Add(id); n++)
            {
                id = string.Create(CultureInfo.InvariantCulture, $"{HeaderHashKeyPrefix}{Convert.ToHexStringLower(headers.Hash)}#{n}");
            }

            if (!_known.ContainsKey(id))
            {
                fetched.Add(ToSummary(new MessageKey(AccountId, id), headers.Headers, sizes[index]));
            }
        }

        _oversizedHeadersWithoutUid.IntersectWith(listed);
        var upserts = Remember(fetched, ids.Contains);
        return new SyncResult
        {
            Kind = complete ? SyncResultKind.CompleteSnapshot : SyncResultKind.Partial,
            FolderId = folderId,
            Upserts = upserts,
            CompleteIdSet = complete ? [.. ids] : null,
            NextCursor = IssueCursor(),
        };
    }

    /// <summary>
    /// Reads the header block of message <paramref name="index"/>: <c>TOP n 0</c> when supported (probed once when the
    /// server sent no CAPA), else a full <c>RETR</c> if the message is small enough and the server does not expire
    /// retrieved messages. Returns null when the headers cannot be read safely. Both transfers are bounded while the data
    /// arrives; a server that sends more throws <see cref="ProviderErrorCategory.LimitExceeded"/> and leaves the session
    /// unusable (the caller's session handling closes it without QUIT).
    /// </summary>
    private async Task<HeaderBlock?> ReadHeadersAsync(Pop3Session session, int index, long? size, CancellationToken cancellationToken)
    {
        var client = session.Client;
        if (_topSupported != false)
        {
            try
            {
                using var stream = await RetrieveHeaderBlockBoundedAsync(session, index, _options.Pop3HeaderMaxBytes, cancellationToken).ConfigureAwait(false);
                if (_topSupported is null)
                {
                    _topSupported = true;
                    UpdateCapabilities(session);
                }

                return await LoadHeaderBlockAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Pop3CommandException) when (_topSupported is null)
            {
                // The probe answered -ERR: no TOP. The session stays usable.
                _topSupported = false;
                UpdateCapabilities(session);
                LogNoTop(_logger, AccountId);
            }
        }

        var maxBytes = _options.Pop3HeaderFallbackMaxBytes;
        if (maxBytes <= 0 || session.ExpiresOnRetrieve || _retrFallbackDisabled)
        {
            return null;
        }

        size ??= await client.GetMessageSizeAsync(index, cancellationToken).ConfigureAwait(false);
        if (size > maxBytes)
        {
            return null;
        }

        Stream message;
        try
        {
            message = await RetrieveBoundedAsync(session, index, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (MailProviderException ex) when (ex.Category == ProviderErrorCategory.LimitExceeded)
        {
            // The server sent more than its LIST size: it cannot be trusted for the fallback again in this process.
            // The connection was aborted mid-transfer, so this listing fails; the next one lists without RETR.
            _retrFallbackDisabled = true;
            LogRetrFallbackDisabled(_logger, AccountId);
            throw;
        }

        using (message)
        {
            return await LoadHeaderBlockAsync(message, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>TOP n 0</c> with <paramref name="maxBytes"/> enforced while the data arrives, like <see cref="RetrieveBoundedAsync"/>:
    /// MailKit buffers the whole response in memory, so an unbounded header block (a hostile server, or one that ignores
    /// the line count) could exhaust memory. A <c>-ERR</c> (no TOP) still surfaces as <see cref="Pop3CommandException"/>.
    /// </summary>
    private static async Task<Stream> RetrieveHeaderBlockBoundedAsync(Pop3Session session, int index, long maxBytes, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var progress = new ByteLimitProgress(maxBytes, limit);
        Stream stream;
        try
        {
            stream = await session.Client.GetStreamAsync(index, true, limit.Token, progress).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (progress.Exceeded && !cancellationToken.IsCancellationRequested)
        {
            throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The server sent a header block larger than the limit; the transfer was stopped.");
        }

        if (progress.Exceeded || stream.Length > maxBytes)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The server sent a header block larger than the limit; the transfer was stopped.");
        }

        return stream;
    }

    /// <summary>
    /// <c>RETR</c> with the size limit enforced while the data arrives (the LIST size is the server's claim and is
    /// not trusted): the transfer is cancelled as soon as more than <paramref name="maxBytes"/> arrived. The session
    /// is unusable afterwards; the caller's session handling closes it without QUIT.
    /// </summary>
    private static async Task<Stream> RetrieveBoundedAsync(Pop3Session session, int index, long maxBytes, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var progress = new ByteLimitProgress(maxBytes, limit);
        session.UsedRetrieve = true;
        Stream stream;
        try
        {
            stream = await session.Client.GetStreamAsync(index, false, limit.Token, progress).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (progress.Exceeded && !cancellationToken.IsCancellationRequested)
        {
            throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The server sent more data than the size it announced for the message; the transfer was stopped.");
        }

        if (progress.Exceeded || stream.Length > maxBytes)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new MailProviderException(ProviderErrorCategory.LimitExceeded, "The message exceeds the configured download size limit.");
        }

        return stream;
    }

    /// <summary>Parses a header block; a block MimeKit refuses (for example a header over the length limit) is kept as malformed.</summary>
    private async Task<HeaderBlock> LoadHeaderBlockAsync(Stream stream, CancellationToken cancellationToken)
    {
        var block = await HeaderBlock.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (block.Headers is null)
        {
            LogMalformedHeaders(_logger, AccountId);
        }

        return block;
    }

    private MessageSummary ToSummary(MessageKey key, HeaderList? headers, long? size)
    {
        var parserOptions = MessageMetadata.CreateParserOptions();
        var now = _context.Time.GetUtcNow();
        return new MessageSummary
        {
            Key = key,
            FolderIds = [InboxFolderId],
            Subject = MessageMetadata.CleanSubject(headers?[HeaderId.Subject]),
            From = MessageMetadata.ToMailAddress(ParseAddresses(parserOptions, headers, HeaderId.From)),
            To = MessageMetadata.ToMailAddresses(ParseAddresses(parserOptions, headers, HeaderId.To)),
            ReceivedUtc = headers is null ? now : MessageMetadata.ReceivedTime(headers, now),
            SizeBytes = size,
            SizeIsApproximate = false,

            // POP3 has no server-side read or flag state (capabilities.md §3): unknown, never "unread".
            IsRead = null,
            IsFlagged = null,
            HasAttachments = headers is null ? null : MessageMetadata.HasAttachmentFromHeaders(headers),
            InternetMessageId = MessageMetadata.CleanMessageId(headers?[HeaderId.MessageId]),
            Headers = MessageMetadata.SelectHeaders(headers, _options.RuleHeaderNames),
        };
    }

    private static InternetAddressList? ParseAddresses(ParserOptions options, HeaderList? headers, HeaderId id)
    {
        var header = headers?.FirstOrDefault(h => h.Id == id);
        return header is not null && InternetAddressList.TryParse(options, header.RawValue, out var list) ? list : null;
    }

    // ---------------------------------------------------------------- deletion (imap-pop3.md §6.4)

    private async Task DeleteAsync(OperationTracker operation, CancellationToken cancellationToken)
    {
        Pop3Session session;
        try
        {
            session = await OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MailProviderException ex)
        {
            operation.FailPending(ex.Category, ex.Message);
            return;
        }

        var marked = new List<MessageKey>();
        try
        {
            if (!session.SupportsUids || IsGmailPop(_account))
            {
                operation.RejectPending(OperationTracker.CapabilityMissing, "This server offers no safe permanent deletion (no UIDL).");
                await session.EndAsync().ConfigureAwait(false);
                return;
            }

            // Fresh UIDL of THIS session: message numbers of earlier sessions are never reused.
            var client = session.Client;
            var uids = client.Count > 0 ? await client.GetMessageUidsAsync(cancellationToken).ConfigureAwait(false) : [];
            var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < uids.Count; i++)
            {
                if (!indexes.TryAdd(uids[i], i))
                {
                    duplicates.Add(uids[i]);
                }
            }

            foreach (var key in operation.PendingKeys.ToList())
            {
                var uid = key.ProviderMessageId;
                if (duplicates.Contains(uid))
                {
                    operation.Fail([key], ProviderErrorCategory.Protocol, "The server reports this identifier for several messages; nothing was deleted.");
                    continue;
                }

                if (!indexes.TryGetValue(uid, out var index))
                {
                    operation.Fail([key], ProviderErrorCategory.NotFound, "The message is no longer on the server.");
                    continue;
                }

                // Re-check the mapping for exactly this message number before marking it.
                var current = await client.GetMessageUidAsync(index, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(current, uid, StringComparison.Ordinal))
                {
                    operation.Fail([key], ProviderErrorCategory.Protocol, "The server changed the message numbering; nothing was deleted.");
                    continue;
                }

                try
                {
                    // One DELE per message (never DeleteMessages: it stops at the first -ERR without saying which failed).
                    await client.DeleteMessageAsync(index, cancellationToken).ConfigureAwait(false);
                    marked.Add(key);
                }
                catch (Pop3CommandException ex)
                {
                    operation.Fail([key], ProviderErrorCategory.Protocol, "The server refused to delete the message: " + ProviderErrors.SafeServerText(ex.StatusText));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // No QUIT: the server never enters UPDATE, nothing is deleted (RFC 1939 §6).
            await session.AbortAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await session.AbortAsync().ConfigureAwait(false);
            var mapped = ProviderErrors.Map(ex);
            operation.FailPending(mapped.Category, "The session ended before QUIT; nothing was deleted. " + mapped.Message);
            return;
        }

        if (marked.Count == 0)
        {
            await session.EndAsync().ConfigureAwait(false);
            return;
        }

        if (!session.Client.IsConnected)
        {
            await session.AbortAsync().ConfigureAwait(false);
            operation.Fail(marked, ProviderErrorCategory.Network, "The connection was lost before QUIT; nothing was deleted.");
            return;
        }

        // QUIT commits the deletions. MailKit ignores the QUIT response (imap-pop3.md §6.2), so the outcome is
        // established by a verifying session below. Not cancellable: the outcome must be reported truthfully.
        await session.EndAsync().ConfigureAwait(false);
        LogDeletionCommitted(_logger, AccountId, marked.Count);
        await VerifyDeletionAsync(operation, marked).ConfigureAwait(false);
    }

    private async Task VerifyDeletionAsync(OperationTracker operation, List<MessageKey> marked)
    {
        if (_lastLoginDelay > TimeSpan.Zero)
        {
            // LOGIN-DELAY forbids an immediate second login; the next synchronization resolves the outcome.
            operation.Pending(marked, "VerificationDeferred", "Deletion was requested; the server allows the confirming login only later.");
            return;
        }

        try
        {
            var verify = await OpenSessionAsync(CancellationToken.None).ConfigureAwait(false);
            IList<string> remaining;
            try
            {
                remaining = verify.Client.Count > 0 ? await verify.Client.GetMessageUidsAsync(CancellationToken.None).ConfigureAwait(false) : [];
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await verify.AbortAsync().ConfigureAwait(false);
                throw ProviderErrors.Map(ex);
            }

            await verify.EndAsync().ConfigureAwait(false);
            var present = remaining.ToHashSet(StringComparer.Ordinal);
            operation.Confirm(marked.Where(k => !present.Contains(k.ProviderMessageId)));
            operation.Fail(marked.Where(k => present.Contains(k.ProviderMessageId)), ProviderErrorCategory.Protocol,
                "The server did not delete the message (QUIT was not accepted).");
            foreach (var key in marked.Where(k => !present.Contains(k.ProviderMessageId)))
            {
                _known.Remove(key.ProviderMessageId);
                _unacknowledged.Remove(key.ProviderMessageId);
            }
        }
        catch (MailProviderException ex)
        {
            LogVerificationFailed(_logger, AccountId, ex.Category);
            operation.Ambiguous(marked, "QUIT was sent, but whether the server deleted the message could not be verified.");
        }
    }

    // ---------------------------------------------------------------- sessions

    private TimeSpan _lastLoginDelay;

    private async Task<T> RunSessionAsync<T>(Func<Pop3Session, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var session = await OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        T result;
        try
        {
            result = await action(session, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await session.AbortAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await session.AbortAsync().ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }

        await session.EndAsync().ConfigureAwait(false);
        return result;
    }

    /// <summary>Connects (TLS policy), authenticates and reads the post-login capabilities.</summary>
    private async Task<Pop3Session> OpenSessionAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var oauthResource = MailServiceConnector.ValidateSettings(_context, MailProtocol.Pop3);
        var client = new Pop3Client();
        try
        {
            await MailServiceConnector.ConnectAsync(client, _context, cancellationToken).ConfigureAwait(false);

            // APOP relies on MD5 and adds nothing under TLS (imap-pop3.md §3).
            client.Capabilities.Disable(Pop3Capability.Apop);
            await MailServiceConnector.AuthenticateAsync(client, _context, oauthResource, cancellationToken).ConfigureAwait(false);

            var session = new Pop3Session(client, _logger, AccountId);
            if (client.Capabilities.Contains(Pop3Capability.Top))
            {
                _topSupported = true;
            }

            _lastLoginDelay = TimeSpan.FromMilliseconds(Math.Max(0, client.LoginDelay));
            UpdateCapabilities(session);
            return session;
        }
        catch (OperationCanceledException)
        {
            await DiscardAsync(client).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await DiscardAsync(client).ConfigureAwait(false);
            throw ProviderErrors.Map(ex);
        }
    }

    private static async Task DiscardAsync(Pop3Client client)
    {
        await MailServiceConnector.CloseQuietlyAsync(client).ConfigureAwait(false);
        client.Dispose();
    }

    private void UpdateCapabilities(Pop3Session session)
    {
        var capabilities = ProviderCapabilities.ExactSize;
        if (!session.ExpiresOnRetrieve)
        {
            capabilities |= ProviderCapabilities.RawMime;
        }

        // Unknown until probed: assume TOP so the first listing tries it (a -ERR switches to the fallback).
        if (_topSupported != false)
        {
            capabilities |= ProviderCapabilities.HeadersOnlyRetrieval;
        }

        if (session.SupportsUids && !IsGmailPop(_account))
        {
            capabilities |= ProviderCapabilities.PermanentDelete;
        }

        Interlocked.Exchange(ref _capabilities, (long)capabilities);
    }

    private static async Task<int> FindIndexAsync(Pop3Session session, string uid, CancellationToken cancellationToken)
    {
        if (!session.SupportsUids)
        {
            throw new MailProviderException(ProviderErrorCategory.NotSupported, "The server does not support message identifiers (UIDL); single messages cannot be retrieved.");
        }

        var uids = session.Client.Count > 0 ? await session.Client.GetMessageUidsAsync(cancellationToken).ConfigureAwait(false) : [];
        var matches = uids.Select((u, i) => (u, i)).Where(p => string.Equals(p.u, uid, StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            1 => matches[0].i,
            0 => throw new MailProviderException(ProviderErrorCategory.NotFound, "The message is no longer on the server."),
            _ => throw new MailProviderException(ProviderErrorCategory.Protocol, "The server reports this identifier for several messages."),
        };
    }

    private string ParseOwnKey(MessageKey key)
    {
        ThrowIfDisposed();
        if (key.AccountId != AccountId)
        {
            throw new ArgumentException("The message belongs to a different account.", nameof(key));
        }

        if (key.ProviderMessageId.StartsWith(HeaderHashKeyPrefix, StringComparison.Ordinal) && !IsValidUid(key.ProviderMessageId))
        {
            throw new MailProviderException(ProviderErrorCategory.NotSupported, "The server does not support message identifiers (UIDL); single messages cannot be retrieved.");
        }

        return IsValidUid(key.ProviderMessageId)
            ? key.ProviderMessageId
            : throw new MailProviderException(ProviderErrorCategory.NotFound, "The message identifier is not valid for this account.");
    }

    /// <summary>RFC 1939 §7: a unique-id is 1 to 70 characters in the range 0x21 to 0x7E.</summary>
    internal static bool IsValidUid(string? uid) =>
        !string.IsNullOrEmpty(uid) && uid.Length <= MaxUidLength && uid.All(c => c is >= '!' and <= '~');

    private static bool IsGmailPop(AccountSettings account) =>
        account.Server?.Host is { } host && GmailPopHosts.Contains(host.Trim().TrimEnd('.'), StringComparer.OrdinalIgnoreCase);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    // ---------------------------------------------------------------- nested types

    /// <summary>One authenticated POP3 session.</summary>
    private sealed class Pop3Session(Pop3Client client, ILogger logger, AccountId accountId)
    {
        public Pop3Client Client { get; } = client;

        public bool SupportsUids { get; } = client.SupportsUids;

        /// <summary>EXPIRE 0: the server may delete every message retrieved with RETR when the session QUITs (RFC 2449 §6.7).</summary>
        public bool ExpiresOnRetrieve { get; } = client.Capabilities.Contains(Pop3Capability.Expire) && client.ExpirePolicy == 0;

        /// <summary>True once RETR was issued; such a session is closed without QUIT.</summary>
        public bool UsedRetrieve { get; set; }

        /// <summary>Ends the session: QUIT unless RETR was used (then the connection is just closed).</summary>
        public async Task EndAsync()
        {
            if (UsedRetrieve)
            {
                await AbortAsync().ConfigureAwait(false);
                return;
            }

            try
            {
                if (Client.IsConnected)
                {
                    await Client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ProtocolException or Pop3CommandException or ServiceNotConnectedException or InvalidOperationException)
            {
                LogQuitFailed(logger, accountId, ex);
            }
            finally
            {
                Client.Dispose();
            }
        }

        /// <summary>Closes the connection without QUIT, so nothing marked in this session is committed.</summary>
        public async Task AbortAsync() => await DiscardAsync(Client).ConfigureAwait(false);
    }

    /// <summary>
    /// A parsed header block and the SHA-256 of its serialized form (identity on servers without UIDL). When MimeKit
    /// refuses the block (imap-pop3.md §7: for example a header longer than the parser limit) <see cref="Headers"/> is
    /// null, the message is listed as malformed (unknown subject and sender), and the hash covers the raw bytes so the
    /// identity stays stable.
    /// </summary>
    private sealed class HeaderBlock(HeaderList? headers, byte[] hash)
    {
        public HeaderList? Headers { get; } = headers;

        public byte[] Hash { get; } = hash;

        public static async Task<HeaderBlock> LoadAsync(Stream stream, CancellationToken cancellationToken)
        {
            // The streams MailKit returns are in memory. Parse with explicit limits, then hash the re-serialized headers.
            stream.Position = 0;
            HeaderList headers;
            try
            {
                headers = await HeaderList.LoadAsync(MessageMetadata.CreateParserOptions(), stream, cancellationToken).ConfigureAwait(false);
            }
            catch (FormatException)
            {
                stream.Position = 0;
                return new HeaderBlock(null, await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            using var memory = new MemoryStream();
            await headers.WriteToAsync(memory, cancellationToken).ConfigureAwait(false);
            return new HeaderBlock(headers, SHA256.HashData(memory.ToArray()));
        }
    }

    /// <summary>Enforces a byte limit on a MailKit transfer by cancelling it as soon as more data arrived.</summary>
    internal sealed class ByteLimitProgress(long maxBytes, CancellationTokenSource cancellation) : ITransferProgress
    {
        private int _exceeded;

        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;

        public void Report(long bytesTransferred, long totalSize) => Report(bytesTransferred);

        public void Report(long bytesTransferred)
        {
            if (bytesTransferred > maxBytes && Interlocked.Exchange(ref _exceeded, 1) == 0)
            {
                cancellation.Cancel();
            }
        }
    }

    // ---------------------------------------------------------------- logging

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: synchronization step {Kind}: {Upserts} new, {Total} on server, took {Duration}.")]
    private static partial void LogSyncCompleted(ILogger logger, AccountId accountId, SyncResultKind kind, int upserts, int? total, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "POP3 account {AccountId}: the server does not support UIDL; messages are identified by their headers and deletion is disabled.")]
    private static partial void LogNoUidl(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: the server does not support TOP; headers are read only from small messages.")]
    private static partial void LogNoTop(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "POP3 account {AccountId}: a message has a malformed header block; it is listed without subject and sender.")]
    private static partial void LogMalformedHeaders(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "POP3 account {AccountId}: the server sent more data than the size it announced; headers are no longer read with RETR in this session of the application.")]
    private static partial void LogRetrFallbackDisabled(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "POP3 account {AccountId}: a message's header block exceeded the size limit; the transfer was stopped and the message is listed without headers.")]
    private static partial void LogHeaderBlockTooLarge(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: repeating the listing in a new session after an oversized header block (attempt {Attempt}).")]
    private static partial void LogHeaderLimitRetry(ILogger logger, AccountId accountId, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "POP3 account {AccountId}: the server reported {Count} duplicate UIDL values; those messages are skipped.")]
    private static partial void LogDuplicateUids(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: operation {OperationId} ({Kind}) rejected locally.")]
    private static partial void LogOperationRejected(ILogger logger, AccountId accountId, Guid operationId, MessageOperationKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: operation {OperationId} ({Kind}): {Confirmed} confirmed, {Failed} failed, {Other} pending or ambiguous.")]
    private static partial void LogOperationFinished(ILogger logger, AccountId accountId, Guid operationId, MessageOperationKind kind, int confirmed, int failed, int other);

    [LoggerMessage(Level = LogLevel.Information, Message = "POP3 account {AccountId}: QUIT sent after marking {Count} messages for deletion; verifying.")]
    private static partial void LogDeletionCommitted(ILogger logger, AccountId accountId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "POP3 account {AccountId}: the deletion could not be verified ({Category}); the outcome is ambiguous.")]
    private static partial void LogVerificationFailed(ILogger logger, AccountId accountId, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Debug, Message = "POP3 account {AccountId}: QUIT failed.")]
    private static partial void LogQuitFailed(ILogger logger, AccountId accountId, Exception exception);
}
