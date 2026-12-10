using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MailMonitor.Desktop.Platform;

/// <summary>
/// Ensures one application instance per user. The first instance owns a named mutex and listens on a
/// named pipe restricted to the current user; a later instance asks it to show its window and exits.
/// </summary>
internal sealed partial class SingleInstanceGuard : IDisposable
{
    private static readonly byte[] ActivateMessage = "ACTIVATE"u8.ToArray();
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _listenerCancellation = new();
    private Task? _listener;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, bool isFirstInstance, string pipeName, ILogger logger)
    {
        _mutex = mutex;
        IsFirstInstance = isFirstInstance;
        _pipeName = pipeName;
        _logger = logger;
    }

    /// <summary>Raised on a thread-pool thread when another instance asked this one to activate.</summary>
    public event EventHandler? ActivationRequested;

    public bool IsFirstInstance { get; }

    /// <summary>Creates the guard for <paramref name="instanceName"/> (normally the product name).</summary>
    public static SingleInstanceGuard Acquire(string instanceName, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        var scope = CreateUserScopedName(instanceName);

        // "Local\" keeps the mutex inside the user's session on Windows; .NET maps it on Unix too.
        var mutex = new Mutex(initiallyOwned: false, "Local\\" + scope, out var createdNew);
        return new SingleInstanceGuard(mutex, createdNew, scope, logger ?? NullLogger.Instance);
    }

    /// <summary>Starts listening for activation requests (first instance only).</summary>
    public void StartListening()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsFirstInstance)
        {
            throw new InvalidOperationException("Only the first instance listens for activation requests.");
        }

        _listener ??= Task.Run(() => ListenAsync(_listenerCancellation.Token));
    }

    /// <summary>
    /// Synchronous variant for <c>Main</c>, which runs before any UI or synchronization context exists.
    /// Returns false when the first instance did not answer.
    /// </summary>
    public bool SignalFirstInstance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)ConnectTimeout.TotalMilliseconds);
            client.Write(ActivateMessage);
            client.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            LogSignalFailed(_logger, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Asks the first instance to bring its window to the front. Returns false when it did not answer.</summary>
    public async Task<bool> SignalFirstInstanceAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            await using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await client.WriteAsync(ActivateMessage, timeout.Token).ConfigureAwait(false);
            await client.FlushAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            LogSignalFailed(_logger, ex.GetType().Name);
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _listenerCancellation.Cancel();
        try
        {
            _listener?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException ex)
        {
            LogListenerStopFailed(_logger, ex.InnerException?.GetType().Name ?? ex.GetType().Name);
        }

        _listenerCancellation.Dispose();

        // Holding the handle is what marks the instance as running; closing it releases the name.
        _mutex.Dispose();
    }

    internal static string CreateUserScopedName(string instanceName)
    {
        var user = GetUserIdentity();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(instanceName + "\n" + user));
        var safeName = new string([.. instanceName.Where(char.IsAsciiLetterOrDigit).Take(32)]);
        return $"{safeName}-{Convert.ToHexStringLower(hash.AsSpan(0, 12))}";
    }

    private static string GetUserIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User?.Value is { } sid)
            {
                return sid;
            }
        }

        return Environment.UserName + "|" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[ActivateMessage.Length];
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                // The pipe is restricted to this user, but the content is still checked: only the
                // fixed activation token triggers anything.
                var read = await server.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                    .ConfigureAwait(false);
                if (read == buffer.Length && buffer.AsSpan().SequenceEqual(ActivateMessage))
                {
                    LogActivationRequested(_logger);
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    LogUnexpectedMessage(_logger, read);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (IOException ex)
            {
                LogListenerError(_logger, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Another instance asked this instance to activate")]
    private static partial void LogActivationRequested(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored an unexpected single-instance message ({Length} bytes)")]
    private static partial void LogUnexpectedMessage(ILogger logger, int length);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Single-instance listener error ({ErrorType}); retrying")]
    private static partial void LogListenerError(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Single-instance listener did not stop cleanly ({ErrorType})")]
    private static partial void LogListenerStopFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not reach the running instance ({ErrorType})")]
    private static partial void LogSignalFailed(ILogger logger, string errorType);
}
