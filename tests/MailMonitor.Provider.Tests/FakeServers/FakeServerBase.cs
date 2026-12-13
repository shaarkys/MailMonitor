using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MailMonitor.Provider.Tests.FakeServers;

/// <summary>How a fake server offers TLS.</summary>
public enum FakeTlsMode
{
    /// <summary>TLS from the first byte (IMAPS/POP3S).</summary>
    Implicit,

    /// <summary>Plain greeting; STARTTLS (IMAP) or STLS (POP3) upgrades the connection.</summary>
    StartTls,

    /// <summary>Plain greeting and the upgrade command is NOT offered (simulates STARTTLS stripping).</summary>
    StartTlsNotOffered,
}

/// <summary>
/// Plumbing shared by the in-process fake IMAP and POP3 servers: a TCP listener on 127.0.0.1 with an ephemeral port,
/// TLS via <see cref="SslStream"/>, line-based I/O that survives a mid-connection TLS upgrade, and a transcript of every
/// command line received (with a flag telling whether it arrived over TLS). This is test infrastructure, not product
/// code: it implements only what MailKit needs for the tests and keeps everything deterministic.
/// </summary>
internal abstract class FakeServerBase : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _connections = [];
    private readonly ConcurrentQueue<ReceivedCommand> _transcript = new();
    private readonly Task _acceptLoop;
    private int _connectionCount;

    protected FakeServerBase(FakeTlsMode mode, X509Certificate2? certificate)
    {
        Mode = mode;
        Certificate = certificate ?? TestCertificates.Loopback;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public FakeTlsMode Mode { get; }

    public X509Certificate2 Certificate { get; }

    public int Port { get; }

    /// <summary>Number of TCP connections accepted so far.</summary>
    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>When set, connections beyond this number are closed immediately after accept.</summary>
    public int? MaxConnections { get; set; }

    /// <summary>Every command line received, in order (secrets are test values only).</summary>
    public IReadOnlyList<ReceivedCommand> Transcript => [.. _transcript];

    /// <summary>True when any received line starts with <paramref name="prefix"/> (case-insensitive, after the IMAP tag).</summary>
    public bool Received(string prefix) => Transcript.Any(c => c.Command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    protected CancellationToken StopToken => _stop.Token;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        await Task.WhenAll(_connections.Select(async t =>
        {
            try
            {
                await t.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Connection handlers end with I/O errors when the server stops; nothing to report.
            }
        })).ConfigureAwait(false);
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Handles one client connection until it closes.</summary>
    protected abstract Task HandleConnectionAsync(Connection connection);

    protected void Record(string command, bool overTls) => _transcript.Enqueue(new ReceivedCommand(command, overTls));

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            var number = Interlocked.Increment(ref _connectionCount);
            if (MaxConnections is { } max && number > max)
            {
                tcp.Dispose();
                continue;
            }

            _connections.Add(Task.Run(() => RunConnectionAsync(tcp)));
        }
    }

    private async Task RunConnectionAsync(TcpClient tcp)
    {
        using (tcp)
        {
            var connection = new Connection(tcp.GetStream(), Certificate);
            try
            {
                if (Mode == FakeTlsMode.Implicit)
                {
                    await connection.UpgradeToTlsAsync(_stop.Token).ConfigureAwait(false);
                }

                await HandleConnectionAsync(connection).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException or SocketException or DropConnectionException)
            {
                // The client went away, the handshake failed (expected in TLS tests) or a test asked for a drop.
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>One client connection with byte-level line reading (no buffering across the TLS upgrade).</summary>
    internal sealed class Connection : IAsyncDisposable
    {
        private readonly Stream _plain;
        private readonly X509Certificate2 _certificate;
        private SslStream? _tls;

        public Connection(Stream plain, X509Certificate2 certificate)
        {
            _plain = plain;
            _certificate = certificate;
        }

        public bool IsTls => _tls is not null;

        private Stream Stream => _tls ?? _plain;

        public async Task UpgradeToTlsAsync(CancellationToken cancellationToken)
        {
            var tls = new SslStream(_plain, leaveInnerStreamOpen: true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
            }, timeout.Token).ConfigureAwait(false);
            _tls = tls;
        }

        /// <summary>Reads one CRLF-terminated line (without the CRLF), or null at end of stream.</summary>
        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var bytes = new List<byte>(128);
            var one = new byte[1];
            while (true)
            {
                var read = await Stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
                }

                if (one[0] == '\n')
                {
                    if (bytes.Count > 0 && bytes[^1] == '\r')
                    {
                        bytes.RemoveAt(bytes.Count - 1);
                    }

                    return Encoding.UTF8.GetString([.. bytes]);
                }

                bytes.Add(one[0]);
                if (bytes.Count > 1_000_000)
                {
                    throw new IOException("Line too long.");
                }
            }
        }

        public async Task<byte[]> ReadExactlyAsync(int count, CancellationToken cancellationToken)
        {
            var buffer = new byte[count];
            await Stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer;
        }

        public Task WriteLineAsync(string line, CancellationToken cancellationToken) => WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"), cancellationToken);

        public async Task WriteAsync(byte[] data, CancellationToken cancellationToken)
        {
            await Stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_tls is not null)
            {
                await _tls.DisposeAsync().ConfigureAwait(false);
            }

            await _plain.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>A command line as received by a fake server.</summary>
internal sealed record ReceivedCommand(string Command, bool OverTls);

/// <summary>Thrown inside a fake server handler to drop the connection without a response.</summary>
internal sealed class DropConnectionException : Exception
{
    public DropConnectionException() : base("Connection dropped by the test server.") { }

    public DropConnectionException(string message) : base(message) { }

    public DropConnectionException(string message, Exception innerException) : base(message, innerException) { }
}
