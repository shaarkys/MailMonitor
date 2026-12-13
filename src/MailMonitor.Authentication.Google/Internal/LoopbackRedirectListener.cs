using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Authentication.Google.Internal;

/// <summary>Parameters of the one authorization response accepted by the listener.</summary>
/// <param name="Code">Authorization code (secret; never logged).</param>
/// <param name="Error">OAuth <c>error</c> code when the authorization failed.</param>
/// <param name="Issuer">RFC 9207 <c>iss</c> parameter, if present.</param>
internal sealed record AuthorizationCallback(string? Code, string? Error, string? Issuer)
{
    public override string ToString() => $"AuthorizationCallback(code={(Code is null ? "none" : "[REDACTED]")}, error={Error ?? "none"})";
}

/// <summary>Text of the static page shown in the browser after the redirect. Plain text; HTML-encoded on output.</summary>
internal sealed record CallbackPageText(string Title, string Message);

/// <summary>
/// Minimal one-shot HTTP/1.1 receiver for the RFC 8252 loopback redirect (oauth-security-checklist
/// R1–R8). Binds only to 127.0.0.1 (fallback [::1]) on an OS-assigned port, accepts exactly one
/// <c>GET /</c> request with the expected <c>Host</c> and <c>state</c>, answers with a static page
/// without external resources, and rejects everything else without consuming the pending flow.
/// </summary>
internal sealed partial class LoopbackRedirectListener : IDisposable
{
    private const int MaxHeaderBytes = 8 * 1024;
    private const int MaxConcurrentConnections = 8;

    // Raw socket option constants for clearing SO_REUSEADDR after bind (checklist R4).
    private const int LinuxSolSocket = 1;
    private const int LinuxSoReuseAddr = 2;
    private const int MacSolSocket = 0xFFFF;
    private const int MacSoReuseAddr = 0x4;

    private readonly Socket _socket;
    private readonly ILogger _logger;
    private readonly string _expectedHost;

    private LoopbackRedirectListener(Socket socket, ILogger logger)
    {
        _socket = socket;
        _logger = logger;
        var endpoint = (IPEndPoint)socket.LocalEndPoint!;
        _expectedHost = endpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[::1]:{endpoint.Port}"
            : $"127.0.0.1:{endpoint.Port}";
        RedirectUri = new Uri($"http://{_expectedHost}/");
    }

    /// <summary>Redirect URI naming the address family and port actually bound, e.g. <c>http://127.0.0.1:50123/</c>.</summary>
    public Uri RedirectUri { get; }

    /// <summary>Binds the listener. IPv4 loopback first, IPv6 loopback only when IPv4 fails (checklist R1a).</summary>
    public static LoopbackRedirectListener Start(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        try
        {
            return new LoopbackRedirectListener(Bind(IPAddress.Loopback, logger), logger);
        }
        catch (SocketException ipv4Error)
        {
            LogIpv4BindFailed(logger, ipv4Error.SocketErrorCode);
            return new LoopbackRedirectListener(Bind(IPAddress.IPv6Loopback, logger), logger);
        }
    }

    private static Socket Bind(IPAddress address, ILogger logger)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // SO_EXCLUSIVEADDRUSE: no other socket can bind the port while the flow is pending.
                socket.ExclusiveAddressUse = true;
            }

            socket.Bind(new IPEndPoint(address, 0));
            ClearReuseAddress(socket, logger);
            socket.Listen(MaxConcurrentConnections);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The .NET runtime sets SO_REUSEADDR on every Unix TCP socket during bind. Clear it again
    /// (checklist R4). Failure is an accepted, logged deviation: PKCE and the single-use state keep a
    /// captured code useless.
    /// </summary>
    private static void ClearReuseAddress(Socket socket, ILogger logger)
    {
        int level;
        int name;
        if (OperatingSystem.IsLinux())
        {
            (level, name) = (LinuxSolSocket, LinuxSoReuseAddr);
        }
        else if (OperatingSystem.IsMacOS())
        {
            (level, name) = (MacSolSocket, MacSoReuseAddr);
        }
        else
        {
            return;
        }

        try
        {
            Span<byte> zero = stackalloc byte[sizeof(int)];
            zero.Clear();
            socket.SetRawSocketOption(level, name, zero);
        }
        catch (SocketException ex)
        {
            LogReuseAddressNotCleared(logger, ex.SocketErrorCode);
        }
    }

    /// <summary>
    /// Waits for the single valid authorization response. Requests with a wrong method, path,
    /// <c>Host</c> or <c>state</c> are answered with an error status and do not end the wait; after
    /// <paramref name="maxInvalidRequests"/> of them the flow is aborted.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="LoopbackCallbackException">Too many invalid requests arrived.</exception>
    public async Task<AuthorizationCallback> WaitForCallbackAsync(
        string expectedState,
        CallbackPageText page,
        int maxInvalidRequests,
        TimeSpan readTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedState);
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var result = new TaskCompletionSource<AuthorizationCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlers = new List<Task>();
        var invalidCount = 0;
        var active = 0;
        Task<Socket>? accept = null;
        try
        {
            while (true)
            {
                accept = _socket.AcceptAsync(loopCts.Token).AsTask();
                var finished = await Task.WhenAny(accept, result.Task).ConfigureAwait(false);
                if (finished == result.Task)
                {
                    break;
                }

                var client = await accept.ConfigureAwait(false);
                accept = null;
                if (Interlocked.Increment(ref active) > MaxConcurrentConnections)
                {
                    Interlocked.Decrement(ref active);
                    client.Dispose();
                    continue;
                }

                handlers.RemoveAll(static t => t.IsCompleted);
                handlers.Add(HandleConnectionAsync(client));
            }

            return await result.Task.ConfigureAwait(false);
        }
        finally
        {
            await loopCts.CancelAsync().ConfigureAwait(false);
            if (accept is not null)
            {
                try
                {
                    (await accept.ConfigureAwait(false)).Dispose();
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // The pending accept was cancelled together with the flow: nothing to clean up.
                }
            }

            await Task.WhenAll(handlers).ConfigureAwait(false);
        }

        async Task HandleConnectionAsync(Socket client)
        {
            try
            {
                using (client)
                {
                    var outcome = await ProcessAsync(client, expectedState, page, readTimeout, timeProvider, loopCts.Token).ConfigureAwait(false);
                    if (outcome is not null)
                    {
                        result.TrySetResult(outcome);
                    }
                    else if (Interlocked.Increment(ref invalidCount) >= maxInvalidRequests)
                    {
                        LogTooManyInvalidRequests(_logger, maxInvalidRequests);
                        result.TrySetException(new LoopbackCallbackException("Too many invalid requests reached the sign-in redirect listener."));
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
                // A browser preconnect that never sent a request, a reset connection or the flow
                // ending: the connection is dropped and the flow keeps waiting.
                LogConnectionDropped(_logger, ex);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }
    }

    /// <summary>Returns the callback for a valid request; null (after answering with an error status) for an invalid one.</summary>
    private async Task<AuthorizationCallback?> ProcessAsync(
        Socket client,
        string expectedState,
        CallbackPageText page,
        TimeSpan readTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        using var readCts = new CancellationTokenSource(readTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readCts.Token);
        var head = await ReadRequestHeadAsync(client, linked.Token).ConfigureAwait(false);
        if (head is null)
        {
            LogInvalidRequest(_logger, "header-too-large");
            await RespondAsync(client, 431, "Request Header Fields Too Large", null, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var parsed = ParseRequest(head);
        string? rejection = parsed switch
        {
            null => "malformed",
            { Method: not "GET" } => "method",
            { Path: not "/" } => "path",
            { Host: var host } when !string.Equals(host, _expectedHost, StringComparison.OrdinalIgnoreCase) => "host",
            { Query: null } => "query",
            _ => null,
        };

        if (rejection is null)
        {
            var query = parsed!.Query!;
            if (!query.TryGetValue("state", out var state) || !FixedTimeEquals(state, expectedState))
            {
                rejection = "state";
            }
            else
            {
                query.TryGetValue("code", out var code);
                query.TryGetValue("error", out var error);
                query.TryGetValue("iss", out var issuer);
                if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error))
                {
                    rejection = "no-code";
                }
                else
                {
                    await RespondAsync(client, 200, "OK", page, cancellationToken).ConfigureAwait(false);
                    return new AuthorizationCallback(
                        string.IsNullOrEmpty(code) ? null : code,
                        string.IsNullOrEmpty(error) ? null : error,
                        issuer);
                }
            }
        }

        // Only the category is logged; never the path, query or state value (checklist L1/L2).
        LogInvalidRequest(_logger, rejection);
        var (status, reason) = rejection switch
        {
            "method" => (405, "Method Not Allowed"),
            "path" => (404, "Not Found"),
            _ => (400, "Bad Request"),
        };
        await RespondAsync(client, status, reason, null, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private static async Task<string?> ReadRequestHeadAsync(Socket client, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                return null;
            }

            var read = await client.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("The connection was closed before a complete request arrived.");
            }

            var searchStart = Math.Max(0, length - 3);
            length += read;
            var end = buffer.AsSpan(searchStart, length - searchStart).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                // Latin-1 keeps every byte; anything non-ASCII in the head is rejected by the parser.
                return Encoding.Latin1.GetString(buffer, 0, searchStart + end);
            }
        }
    }

    internal sealed record ParsedRequest(string Method, string Path, string? Host, Dictionary<string, string>? Query);

    /// <summary>Parses the request line and headers. Returns null for anything that is not a well-formed HTTP/1.x request.</summary>
    internal static ParsedRequest? ParseRequest(string head)
    {
        foreach (var c in head)
        {
            if (c > 0x7E || (c < 0x20 && c is not '\r' and not '\n' and not '\t'))
            {
                return null;
            }
        }

        var lines = head.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3
            || requestLine[2] is not ("HTTP/1.1" or "HTTP/1.0")
            || !requestLine[1].StartsWith('/'))
        {
            return null;
        }

        string? host = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return null;
            }

            if (lines[i].AsSpan(0, colon).Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (host is not null)
                {
                    return null;
                }

                host = lines[i][(colon + 1)..].Trim();
            }
        }

        var target = requestLine[1];
        var questionMark = target.IndexOf('?', StringComparison.Ordinal);
        var path = questionMark < 0 ? target : target[..questionMark];
        var query = questionMark < 0 ? new Dictionary<string, string>(StringComparer.Ordinal) : ParseQuery(target[(questionMark + 1)..]);
        return new ParsedRequest(requestLine[0], path, host, query);
    }

    /// <summary>Parses an <c>application/x-www-form-urlencoded</c> query. Duplicate parameters are invalid (RFC 6749 §3.1).</summary>
    internal static Dictionary<string, string>? ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (query.Length == 0)
        {
            return result;
        }

        var fragment = query.IndexOf('#', StringComparison.Ordinal);
        if (fragment >= 0)
        {
            query = query[..fragment];
        }

        foreach (var pair in query.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }

            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Decode(equals < 0 ? pair : pair[..equals]);
            var value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]);
            if (key is null || value is null || !result.TryAdd(key, value))
            {
                return null;
            }
        }

        return result;

        static string? Decode(string s)
        {
            // Strict percent-encoding: every '%' must start a two-digit hex escape.
            for (var i = s.IndexOf('%', StringComparison.Ordinal); i >= 0; i = s.IndexOf('%', i + 1))
            {
                if (i + 2 >= s.Length || !char.IsAsciiHexDigit(s[i + 1]) || !char.IsAsciiHexDigit(s[i + 2]))
                {
                    return null;
                }
            }

            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }
    }

    private static bool FixedTimeEquals(string actual, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected));

    private static async Task RespondAsync(Socket client, int status, string reason, CallbackPageText? page, CancellationToken cancellationToken)
    {
        var body = page is null
            ? $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>{status}</title></head><body><p>{status} {reason}</p></body></html>"
            : $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>{WebUtility.HtmlEncode(page.Title)}</title></head><body><h1>{WebUtility.HtmlEncode(page.Title)}</h1><p>{WebUtility.HtmlEncode(page.Message)}</p></body></html>";
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headers =
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Pragma: no-cache\r\n" +
            "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await client.SendAsync(headerBytes, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        await client.SendAsync(bodyBytes, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        client.Shutdown(SocketShutdown.Send);
    }

    public void Dispose() => _socket.Dispose();

    [LoggerMessage(EventId = 4400, Level = LogLevel.Warning, Message = "Binding the sign-in redirect listener to 127.0.0.1 failed ({SocketError}); falling back to [::1].")]
    private static partial void LogIpv4BindFailed(ILogger logger, SocketError socketError);

    [LoggerMessage(EventId = 4401, Level = LogLevel.Warning, Message = "SO_REUSEADDR could not be cleared on the sign-in redirect listener ({SocketError}); continuing (accepted deviation, PKCE and single-use state still protect the flow).")]
    private static partial void LogReuseAddressNotCleared(ILogger logger, SocketError socketError);

    [LoggerMessage(EventId = 4402, Level = LogLevel.Warning, Message = "Rejected a request to the sign-in redirect listener ({Reason}).")]
    private static partial void LogInvalidRequest(ILogger logger, string reason);

    [LoggerMessage(EventId = 4403, Level = LogLevel.Warning, Message = "The sign-in was aborted after {Count} invalid requests to the redirect listener.")]
    private static partial void LogTooManyInvalidRequests(ILogger logger, int count);

    [LoggerMessage(EventId = 4404, Level = LogLevel.Debug, Message = "A connection to the sign-in redirect listener was dropped.")]
    private static partial void LogConnectionDropped(ILogger logger, Exception exception);
}

/// <summary>The loopback listener gave up because of invalid requests.</summary>
internal sealed class LoopbackCallbackException : Exception
{
    public LoopbackCallbackException(string message) : base(message) { }

    public LoopbackCallbackException() { }

    public LoopbackCallbackException(string message, Exception innerException) : base(message, innerException) { }
}
