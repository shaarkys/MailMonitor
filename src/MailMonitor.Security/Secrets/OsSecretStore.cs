using System.Diagnostics;
using System.Security.Cryptography;
using MailMonitor.Core.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client.Extensions.Msal;

namespace MailMonitor.Security.Secrets;

/// <summary>
/// <see cref="ISecretStore"/> backed by the operating system's protected storage through the
/// generic <see cref="Storage"/> API of Microsoft.Identity.Client.Extensions.Msal. Each secret is
/// its own storage item:
/// <list type="bullet">
/// <item><description>Windows: a DPAPI (CurrentUser) encrypted file "&lt;SecretsDirectory&gt;/&lt;id&gt;.bin".</description></item>
/// <item><description>macOS: a Keychain item, service "&lt;ApplicationName&gt;.Secrets", account = reference ID.</description></item>
/// <item><description>Linux: a libsecret item in the persisted "default" collection, schema "&lt;ApplicationId&gt;.secrets", attribute = reference ID.</description></item>
/// </list>
/// The store fails closed: when the backend is unusable every operation throws
/// <see cref="SecretStoreException"/>. Unprotected (plaintext) storage options are never used.
/// Operations are serialized within the process; there is no cross-process lock because every
/// secret lives in its own item and references are never shared between writers.
/// </summary>
public sealed partial class OsSecretStore : ISecretStore, IDisposable
{
    private const string LinuxCollection = "default";
    private const string ItemFileExtension = ".bin";
    private const string ProbeItemPrefix = "probe-";

    private readonly SecretStoreOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OsSecretStore> _logger;
    private readonly TraceSource _msalTrace;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _backendName;
    private readonly bool _platformSupported;

    private SecretStoreStatus? _cachedStatus;
    private DateTimeOffset _cachedStatusExpiresUtc;

    public OsSecretStore(SecretStoreOptions options, TimeProvider timeProvider, ILogger<OsSecretStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options.Validate();
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<OsSecretStore>.Instance;

        // MSAL's default trace source writes to the debugger output; diagnostics are logged by this
        // class instead (without exception messages from the native layer), so tracing is off.
        _msalTrace = new TraceSource("MailMonitor.Security.OsSecretStore", SourceLevels.Off);
        _msalTrace.Listeners.Clear();

        (_backendName, _platformSupported) = OperatingSystem.IsWindows() ? ("Windows DPAPI (current user)", true)
            : OperatingSystem.IsMacOS() ? ("macOS Keychain", true)
            : OperatingSystem.IsLinux() ? ("Secret Service (libsecret)", true)
            : ("unsupported platform", false);
    }

    /// <summary>Human-readable name of the backend in use.</summary>
    public string BackendName => _backendName;

    /// <inheritdoc />
    public async Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetStatusCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        EnsureNotEmpty(secret);
        var reference = SecretReference.New();
        await WriteAsync(reference, secret, "create", cancellationToken).ConfigureAwait(false);
        return reference;
    }

    /// <summary>
    /// Replaces the secret stored under <paramref name="reference"/>. If the item no longer exists
    /// it is written again under the same reference.
    /// </summary>
    public Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        EnsureNotEmpty(secret);
        return WriteAsync(reference, secret, "update", cancellationToken);
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        var (canonicalId, itemName) = SecretReferenceValidator.Canonicalize(reference);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureAvailableAsync(cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsWindows() && !File.Exists(GetItemFilePath(itemName)))
            {
                return null;
            }

            byte[] data;
            try
            {
                data = await Task.Run(() => CreateStorage(canonicalId, itemName).ReadData(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Fail("read", ex);
            }

            // Empty secrets are never written (see EnsureNotEmpty), so empty data means "no item".
            return data is { Length: > 0 } ? data : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        var (canonicalId, itemName) = SecretReferenceValidator.Canonicalize(reference);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureAvailableAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Task.Run(() => CreateStorage(canonicalId, itemName).Clear(ignoreExceptions: false), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Fail("delete", ex);
            }

            LogSecretDeleted(_logger, canonicalId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        _msalTrace.Close();
    }

    private async Task WriteAsync(SecretReference reference, ReadOnlyMemory<byte> secret, string operation, CancellationToken cancellationToken)
    {
        var (canonicalId, itemName) = SecretReferenceValidator.Canonicalize(reference);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureAvailableAsync(cancellationToken).ConfigureAwait(false);
            var buffer = secret.ToArray();
            try
            {
                await Task.Run(() => CreateStorage(canonicalId, itemName).WriteData(buffer), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Fail(operation, ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }

            LogSecretWritten(_logger, operation, canonicalId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureAvailableAsync(CancellationToken cancellationToken)
    {
        var status = await GetStatusCoreAsync(cancellationToken).ConfigureAwait(false);
        if (status.Availability != SecretStoreAvailability.Available)
        {
            throw new SecretStoreException($"Secure credential storage ({_backendName}) is not available: {status.Detail}");
        }
    }

    // Caller must hold _gate.
    private async Task<SecretStoreStatus> GetStatusCoreAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (_cachedStatus is not null && now < _cachedStatusExpiresUtc)
        {
            return _cachedStatus;
        }

        SecretStoreStatus status;
        if (!_platformSupported)
        {
            status = new SecretStoreStatus(SecretStoreAvailability.Unavailable, _backendName, "No supported operating-system credential store exists on this platform.");
        }
        else
        {
            status = await ProbeAsync(cancellationToken).ConfigureAwait(false);
        }

        _cachedStatus = status;
        _cachedStatusExpiresUtc = now + _options.StatusCacheDuration;
        return status;
    }

    private async Task<SecretStoreStatus> ProbeAsync(CancellationToken cancellationToken)
    {
        var probeName = ProbeItemPrefix + Guid.NewGuid().ToString("N");
        try
        {
            // VerifyPersistence writes, reads back and clears a dummy value in this probe item.
            await Task.Run(() => CreateStorage(probeName, probeName).VerifyPersistence(), cancellationToken).ConfigureAwait(false);
            return new SecretStoreStatus(SecretStoreAvailability.Available, _backendName, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogProbeFailed(_logger, _backendName, ex.GetType().Name);
            return new SecretStoreStatus(SecretStoreAvailability.Unavailable, _backendName, DescribeProbeFailure(ex));
        }
    }

    private static string DescribeProbeFailure(Exception ex)
    {
        // Native error texts can contain paths or localized system messages; only a category and
        // a platform hint are reported to the user.
        var hint = OperatingSystem.IsLinux()
            ? " Make sure a Secret Service provider (for example GNOME Keyring or KDE Wallet with the Secret Service interface enabled) is running and unlocked."
            : OperatingSystem.IsMacOS()
                ? " Make sure the login keychain is unlocked and access was allowed."
                : " Make sure the user profile is loaded and the secrets folder is writable.";
        return $"The storage self-test failed ({ex.GetType().Name}).{hint}";
    }

    private SecretStoreException Fail(string operation, Exception ex)
    {
        // A failed operation may mean the backend went away; probe again on the next call.
        _cachedStatus = null;
        LogOperationFailed(_logger, operation, _backendName, ex.GetType().Name);
        var message = ex is CryptographicException
            ? $"The secret could not be decrypted during {operation} ({_backendName}); it may have been created by another user or machine."
            : $"The secret {operation} operation failed in {_backendName} ({ex.GetType().Name}).";
        return new SecretStoreException(message, ex);
    }

    private string GetItemFilePath(string itemName) => Path.Combine(_options.SecretsDirectory, itemName + ItemFileExtension);

    private Storage CreateStorage(string accountName, string itemName)
    {
        // Only the protected backends are configured; WithUnprotectedFile/WithLinuxUnprotectedFile
        // are deliberately never called, so the store cannot degrade to plaintext.
        var properties = new StorageCreationPropertiesBuilder(itemName + ItemFileExtension, _options.SecretsDirectory)
            .WithMacKeyChain(_options.ApplicationName + ".Secrets", accountName)
            .WithLinuxKeyring(
                _options.ApplicationId + ".secrets",
                LinuxCollection,
                _options.ApplicationName + " secret",
                new KeyValuePair<string, string>("secret-ref", accountName),
                new KeyValuePair<string, string>("application", _options.ApplicationId))
            .Build();
        return Storage.Create(properties, _msalTrace);
    }

    private static void EnsureNotEmpty(ReadOnlyMemory<byte> secret)
    {
        // The backends cannot distinguish an empty item from a missing one, and MSAL writes empty
        // data without protection, so empty secrets are rejected.
        if (secret.IsEmpty)
        {
            throw new ArgumentException("A secret must not be empty.", nameof(secret));
        }
    }

    [LoggerMessage(EventId = 100, Level = LogLevel.Warning, Message = "Secret store self-test failed for {Backend} ({ExceptionType}).")]
    private static partial void LogProbeFailed(ILogger logger, string backend, string exceptionType);

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning, Message = "Secret {Operation} failed in {Backend} ({ExceptionType}).")]
    private static partial void LogOperationFailed(ILogger logger, string operation, string backend, string exceptionType);

    [LoggerMessage(EventId = 102, Level = LogLevel.Debug, Message = "Secret {Operation} succeeded for {Reference}.")]
    private static partial void LogSecretWritten(ILogger logger, string operation, string reference);

    [LoggerMessage(EventId = 103, Level = LogLevel.Debug, Message = "Secret deleted for {Reference}.")]
    private static partial void LogSecretDeleted(ILogger logger, string reference);
}
