using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Providers.MailKit;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>Result of an explicit connection test (account wizard, accounts window).</summary>
/// <param name="Success">Connected, secured and signed in.</param>
/// <param name="Capabilities">What the server offers (meaningful only on success).</param>
/// <param name="ErrorCategory">Sanitized failure category; null on success.</param>
/// <param name="Detail">Provider detail text (English, sanitized by the provider, never a credential); null on success.</param>
/// <param name="Folders">Folders listed after a successful test when requested; empty otherwise.</param>
/// <param name="FolderListFailed">The test succeeded but listing the folders failed.</param>
internal sealed record ConnectionTestOutcome(
    bool Success,
    ProviderCapabilities Capabilities,
    ProviderErrorCategory? ErrorCategory,
    string? Detail,
    IReadOnlyList<MailFolder> Folders,
    bool FolderListFailed = false)
{
    public static ConnectionTestOutcome Failed(ProviderErrorCategory category, string? detail) =>
        new(false, ProviderCapabilities.None, category, detail, []);
}

/// <summary>
/// Runs connection tests on short-lived provider instances that are not shared with background monitoring.
/// </summary>
internal interface IConnectionTester
{
    /// <summary>
    /// Connects, secures, signs in and reads the capabilities of <paramref name="account"/>, then disconnects.
    /// When <paramref name="password"/> is given it is used for this test only: it is held in memory for the
    /// duration of the call and nothing is written to the secret store or the configuration. Without a password,
    /// the account's stored credentials are used, but only for the server they are stored for: a test that would send them
    /// to another host is refused (<see cref="AccountConnectionPolicy"/>). Provider failures are returned, not thrown;
    /// <see cref="OperationCanceledException"/> is thrown when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    Task<ConnectionTestOutcome> TestAsync(AccountSettings account, ReadOnlyMemory<byte>? password, bool listFolders, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IConnectionTester"/>
internal sealed partial class ConnectionTester : IConnectionTester
{
    private readonly MailKitProviderOptions _mailKitOptions;
    private readonly IReadOnlyList<IMailProviderFactory> _factories;
    private readonly IOAuthProviderRegistry? _oauthRegistry;
    private readonly IAccessTokenProvider? _tokenProvider;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly IAccountService? _accounts;

    public ConnectionTester(
        MailKitProviderOptions mailKitOptions,
        IEnumerable<IMailProviderFactory> factories,
        IEnumerable<IOAuthProviderRegistry> oauthRegistries,
        IEnumerable<IAccessTokenProvider> tokenProviders,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        IAccountService? accounts = null)
    {
        ArgumentNullException.ThrowIfNull(mailKitOptions);
        ArgumentNullException.ThrowIfNull(factories);
        ArgumentNullException.ThrowIfNull(oauthRegistries);
        ArgumentNullException.ThrowIfNull(tokenProviders);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _mailKitOptions = mailKitOptions;
        _factories = [.. factories];
        _oauthRegistry = oauthRegistries.LastOrDefault();
        _tokenProvider = tokenProviders.LastOrDefault();
        _time = timeProvider;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ConnectionTester>();
        _accounts = accounts;
    }

    public async Task<ConnectionTestOutcome> TestAsync(
        AccountSettings account,
        ReadOnlyMemory<byte>? password,
        bool listFolders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);

        // The provider work (TLS handshake, DNS) must never run on the UI thread.
        return await Task.Run(() => TestCoreAsync(account, password, listFolders, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<ConnectionTestOutcome> TestCoreAsync(
        AccountSettings account,
        ReadOnlyMemory<byte>? password,
        bool listFolders,
        CancellationToken cancellationToken)
    {
        if (await WouldExposeStoredCredentialsAsync(account, password is not null, cancellationToken).ConfigureAwait(false))
        {
            LogTestRefused(_logger, account.Id);
            return ConnectionTestOutcome.Failed(ProviderErrorCategory.Configuration, "The stored credentials belong to another server.");
        }

        using var transientSecret = password is { } bytes ? new TransientSecretStore(bytes) : null;
        IMailProvider provider;
        try
        {
            provider = CreateProvider(account, transientSecret);
        }
        catch (MailProviderException ex)
        {
            LogTestFailed(_logger, account.Id, account.Protocol, ex.Category);
            return ConnectionTestOutcome.Failed(ex.Category, ex.Message);
        }

        await using (provider.ConfigureAwait(false))
        {
            try
            {
                var result = await provider.TestConnectionAsync(cancellationToken).ConfigureAwait(false);
                if (!result.Success)
                {
                    var category = result.ErrorCategory ?? ProviderErrorCategory.Unknown;
                    LogTestFailed(_logger, account.Id, account.Protocol, category);
                    return ConnectionTestOutcome.Failed(category, result.Detail);
                }

                IReadOnlyList<MailFolder> folders = [];
                var folderListFailed = false;
                if (listFolders && result.Capabilities.HasFlag(ProviderCapabilities.Folders))
                {
                    try
                    {
                        folders = await provider.GetFoldersAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (MailProviderException ex)
                    {
                        LogFoldersFailed(_logger, account.Id, ex.Category);
                        folderListFailed = true;
                    }
                }

                LogTestSucceeded(_logger, account.Id, account.Protocol, result.Capabilities, folders.Count);
                return new ConnectionTestOutcome(true, result.Capabilities, null, null, folders, folderListFailed);
            }
            catch (MailProviderException ex)
            {
                LogTestFailed(_logger, account.Id, account.Protocol, ex.Category);
                return ConnectionTestOutcome.Failed(ex.Category, ex.Message);
            }
            finally
            {
                await DisconnectQuietlyAsync(provider, account.Id).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Compares the account to test with the stored one: a stored password or an OAuth token must never reach another host.
    /// Accounts that are not stored yet (wizard) have no stored credentials.
    /// </summary>
    private async Task<bool> WouldExposeStoredCredentialsAsync(AccountSettings account, bool hasTypedPassword, CancellationToken cancellationToken)
    {
        if (_accounts is null || account.Id.IsEmpty)
        {
            return false;
        }

        var accounts = await _accounts.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        return accounts.FirstOrDefault(a => a.Id == account.Id) is { } stored
            && (AccountConnectionPolicy.ChangesOAuthServer(stored, account)
                || (!hasTypedPassword && AccountConnectionPolicy.RequiresNewPassword(stored, account)));
    }

    private IMailProvider CreateProvider(AccountSettings account, TransientSecretStore? transientSecret)
    {
        if (transientSecret is null)
        {
            var factory = _factories.FirstOrDefault(f => f.Supports(account.Protocol))
                ?? throw new MailProviderException(ProviderErrorCategory.Configuration, $"No mail provider is available for protocol {account.Protocol}.");
            return factory.Create(account);
        }

        if (account.Protocol is not (MailProtocol.Imap or MailProtocol.Pop3))
        {
            throw new MailProviderException(ProviderErrorCategory.Configuration, "A password can only be tested for IMAP and POP3 accounts.");
        }

        // A dedicated factory whose only secret is the password typed in the wizard: the test cannot read or write
        // any stored secret, and nothing is persisted.
        var testAccount = account with
        {
            Authentication = account.Authentication with { PasswordReference = transientSecret.Reference },
        };
        var testFactory = new MailKitProviderFactory(_mailKitOptions, transientSecret, _tokenProvider, _oauthRegistry, _time, _loggerFactory);
        return testFactory.Create(testAccount);
    }

    private async Task DisconnectQuietlyAsync(IMailProvider provider, AccountId accountId)
    {
        try
        {
            await provider.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The provider is disposed right after; a failing logout does not change the test result.
            var errorType = ex.GetType().Name;
            LogDisconnectFailed(_logger, accountId, errorType);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connection test of account {AccountId} ({Protocol}) succeeded: capabilities {Capabilities}, {FolderCount} folder(s)")]
    private static partial void LogTestSucceeded(ILogger logger, AccountId accountId, MailProtocol protocol, ProviderCapabilities capabilities, int folderCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connection test of account {AccountId} refused: the stored credentials belong to another server")]
    private static partial void LogTestRefused(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connection test of account {AccountId} ({Protocol}) failed ({Category})")]
    private static partial void LogTestFailed(ILogger logger, AccountId accountId, MailProtocol protocol, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Listing the folders of account {AccountId} during the connection test failed ({Category})")]
    private static partial void LogFoldersFailed(ILogger logger, AccountId accountId, ProviderErrorCategory category);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing the test connection of account {AccountId} failed ({ErrorType})")]
    private static partial void LogDisconnectFailed(ILogger logger, AccountId accountId, string errorType);
}

/// <summary>
/// Single-secret, memory-only <see cref="ISecretStore"/> for one connection test. It holds a copy of the password
/// typed by the user, hands out copies on read, refuses every write and clears its copy when disposed.
/// </summary>
internal sealed class TransientSecretStore : ISecretStore, IDisposable
{
    private readonly byte[] _secret;
    private bool _disposed;

    public TransientSecretStore(ReadOnlyMemory<byte> secret)
    {
        _secret = secret.ToArray();
        Reference = SecretReference.New();
    }

    public SecretReference Reference { get; }

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SecretStoreStatus(SecretStoreAvailability.Available, "memory (connection test)", null));

    public Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken) =>
        throw new SecretStoreException("The connection-test credential store is read-only.");

    public Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken) =>
        throw new SecretStoreException("The connection-test credential store is read-only.");

    public Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(reference == Reference ? (byte[]?)_secret.ToArray() : null);
    }

    public Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Array.Clear(_secret);
        }
    }
}
