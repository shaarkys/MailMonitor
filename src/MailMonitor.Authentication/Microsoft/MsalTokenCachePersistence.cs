using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailMonitor.Core.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Microsoft.Identity.Client.Extensions.Msal;

namespace MailMonitor.Authentication.Microsoft;

/// <summary>Attaches persistent, OS-protected storage to an MSAL token cache.</summary>
public interface IMsalTokenCachePersistence
{
    /// <summary>
    /// Registers <paramref name="tokenCache"/> with the protected cache of <paramref name="clientId"/>. Throws
    /// <see cref="TokenAcquisitionException"/> when the protected storage does not pass its self-test; the cache is
    /// then not registered and must not be used.
    /// </summary>
    Task AttachAsync(ITokenCache tokenCache, string clientId, CancellationToken cancellationToken);
}

/// <summary>
/// MSAL token cache persistence through <see cref="MsalCacheHelper"/> (Microsoft.Identity.Client.Extensions.Msal):
/// Windows DPAPI (current user) encrypted file, macOS Keychain, Linux Secret Service (persisted "default" collection).
/// One cache per client ID, so different registrations never share refresh tokens. Fails closed: the helper is used
/// only after <see cref="MsalCacheHelper.VerifyPersistence"/> succeeded, and the unprotected-file options are never
/// configured, so there is no plaintext fallback (same policy as <c>OsSecretStore</c>, ADR 0005).
/// </summary>
public sealed partial class MsalTokenCachePersistence : IMsalTokenCachePersistence, IDisposable
{
    private const string LinuxCollection = "default";

    private readonly MicrosoftAuthenticationOptions _options;
    private readonly ILogger _logger;
    private readonly TraceSource _trace;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, MsalCacheHelper> _helpers = new(StringComparer.Ordinal);

    public MsalTokenCachePersistence(MicrosoftAuthenticationOptions options, ILogger<MsalTokenCachePersistence> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        options.Validate();
        _options = options;
        _logger = logger;

        // The extension library traces to the debugger by default; failures are logged by this class instead.
        _trace = new TraceSource("MailMonitor.Authentication.MsalCache", SourceLevels.Off);
        _trace.Listeners.Clear();
    }

    /// <summary>File name of the cache of <paramref name="clientId"/> (derived from a hash; the ID is not in the name).</summary>
    public static string CacheFileName(string clientId) => $"msal-{ClientKey(clientId)}.cache";

    public async Task AttachAsync(ITokenCache tokenCache, string clientId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenCache);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_helpers.TryGetValue(clientId, out var helper))
            {
                helper = await CreateVerifiedHelperAsync(clientId, cancellationToken).ConfigureAwait(false);
                _helpers.Add(clientId, helper);
            }

            helper.RegisterCache(tokenCache);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        _trace.Close();
    }

    private async Task<MsalCacheHelper> CreateVerifiedHelperAsync(string clientId, CancellationToken cancellationToken)
    {
        var key = ClientKey(clientId);
        try
        {
            Directory.CreateDirectory(_options.CacheDirectory!);

            // Only protected backends are configured; WithUnprotectedFile / WithLinuxUnprotectedFile are never called.
            var properties = new StorageCreationPropertiesBuilder(CacheFileName(clientId), _options.CacheDirectory)
                .WithMacKeyChain(_options.ApplicationName + ".MSAL", "MSALCache-" + key)
                .WithLinuxKeyring(
                    _options.ApplicationId + ".msal",
                    LinuxCollection,
                    _options.ApplicationName + " Microsoft token cache",
                    new KeyValuePair<string, string>("client", key),
                    new KeyValuePair<string, string>("application", _options.ApplicationId))
                .Build();

            var helper = await MsalCacheHelper.CreateAsync(properties, _trace).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Write -> read -> clear self-test; throws MsalCachePersistenceException when encryption or the keyring is unusable.
            await Task.Run(helper.VerifyPersistence, cancellationToken).ConfigureAwait(false);
            LogCacheReady(_logger, key);
            return helper;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogCacheUnavailable(_logger, key, ex.GetType().Name);
            throw new TokenAcquisitionException(TokenFailureKind.Unknown, DescribeFailure(ex));
        }
    }

    private static string DescribeFailure(Exception ex)
    {
        var hint = OperatingSystem.IsLinux()
            ? " Make sure a Secret Service provider (for example GNOME Keyring or KDE Wallet with the Secret Service interface) is running and unlocked."
            : OperatingSystem.IsMacOS()
                ? " Make sure the login keychain is unlocked and access was allowed."
                : " Make sure the user profile is loaded and the secrets folder is writable.";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Secure storage for Microsoft sign-in tokens is unavailable ({ex.GetType().Name}); tokens are never stored unprotected, so Microsoft sign-in cannot be used.{hint}");
    }

    private static string ClientKey(string clientId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientId.Trim().ToLowerInvariant())))[..16];

    [LoggerMessage(EventId = 4100, Level = LogLevel.Debug, Message = "Protected Microsoft token cache {CacheKey} is ready.")]
    private static partial void LogCacheReady(ILogger logger, string cacheKey);

    [LoggerMessage(EventId = 4101, Level = LogLevel.Error, Message = "Protected Microsoft token cache {CacheKey} failed its self-test ({ExceptionType}); Microsoft sign-in is disabled (no unprotected fallback).")]
    private static partial void LogCacheUnavailable(ILogger logger, string cacheKey, string exceptionType);
}
