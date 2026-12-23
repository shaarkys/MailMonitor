using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Configuration;
using MailMonitor.Application.Internal;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Application.Accounts;

/// <summary>
/// Account lifecycle on top of the configuration store. Every load-modify-save sequence holds the
/// shared <see cref="ConfigurationWriteGate"/>, so concurrent account actions and other configuration
/// writers (settings, window layout) cannot overwrite each other's changes.
/// </summary>
public sealed partial class AccountService : IAccountService, IDisposable
{
    private const string CopySuffix = " (copy)";

    private readonly IConfigurationStore _configurationStore;
    private readonly ISecretStore _secretStore;
    private readonly IMailboxCache _cache;
    private readonly IMailProviderRegistry _providers;
    private readonly IAccessTokenProvider? _tokenProvider;
    private readonly ILogger<AccountService> _logger;
    private readonly ConfigurationWriteGate _configurationLock;
    private readonly bool _ownsConfigurationLock;
    private readonly AccountSyncGate _syncGate;

    public AccountService(
        IConfigurationStore configurationStore,
        ISecretStore secretStore,
        IMailboxCache cache,
        IMailProviderRegistry providers,
        IEnumerable<IAccessTokenProvider> tokenProviders,
        ILogger<AccountService> logger,
        ConfigurationWriteGate? writeGate = null,
        AccountSyncGate? syncGate = null)
    {
        ArgumentNullException.ThrowIfNull(configurationStore);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(tokenProviders);
        ArgumentNullException.ThrowIfNull(logger);
        _configurationStore = configurationStore;
        _secretStore = secretStore;
        _cache = cache;
        _providers = providers;

        // Optional: Phase 1 registers no token provider; the last registration wins like GetService.
        _tokenProvider = tokenProviders.LastOrDefault();
        _logger = logger;
        _ownsConfigurationLock = writeGate is null;
        _configurationLock = writeGate ?? new ConfigurationWriteGate();
        _syncGate = syncGate ?? new AccountSyncGate();
    }

    public event EventHandler? AccountsChanged;

    /// <summary>
    /// Raises <see cref="AccountsChanged"/> after the accounts were changed by a configuration write that did not go
    /// through this service (for example an import committed by the import target under the shared write gate), so
    /// the sync coordinator and the UI reload them.
    /// </summary>
    public void NotifyAccountsChangedExternally() => RaiseAccountsChanged();

    public async Task<IReadOnlyList<AccountSettings>> GetAccountsAsync(CancellationToken cancellationToken)
    {
        var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. configuration.Accounts.OrderBy(a => a.SortOrder)];
    }

    public async Task<AccountSettings> AddAsync(AccountSettings account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);

        AccountSettings added;
        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var id = account.Id.IsEmpty ? AccountId.New() : account.Id;
            if (configuration.Accounts.Any(a => a.Id == id))
            {
                throw AccountValidator.CreateException(AccountValidationError.DuplicateAccountId);
            }

            var nextSortOrder = configuration.Accounts.Count == 0 ? 0 : configuration.Accounts.Max(a => a.SortOrder) + 1;
            added = account with { Id = id, SortOrder = nextSortOrder };
            AccountValidator.EnsureValid(added);

            await SaveAccountsAsync(configuration, [.. configuration.Accounts, added], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configurationLock.Release();
        }

        LogAccountAdded(_logger, added.Id, added.Protocol);
        RaiseAccountsChanged();
        return added;
    }

    public Task<AccountSettings> UpdateAsync(AccountSettings account, CancellationToken cancellationToken) =>
        UpdateCoreAsync(account, null, cancellationToken);

    public Task<AccountSettings> UpdateWithPasswordAsync(AccountSettings account, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken)
    {
        if (utf8Password.IsEmpty)
        {
            throw AccountValidator.CreateException(AccountValidationError.PasswordEmpty);
        }

        return UpdateCoreAsync(account, utf8Password, cancellationToken);
    }

    private async Task<AccountSettings> UpdateCoreAsync(AccountSettings account, ReadOnlyMemory<byte>? newPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        AccountValidator.EnsureValid(account);
        var usesPassword = account.Authentication.Kind is AuthenticationKind.Password or AuthenticationKind.AppPassword;
        if (newPassword is not null && !usesPassword)
        {
            throw AccountValidator.CreateException(AccountValidationError.PasswordNotApplicable);
        }

        SecretReference? orphanedSecret = null;
        var mailboxReset = false;
        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var existing = FindRequired(configuration, account.Id);
            EnsureChangeAllowed(existing, account, newPassword is not null);

            // The password reference is owned by this service (SetPasswordAsync): an edited account
            // keeps its stored password while it uses password authentication, and the secret is
            // deleted once the account switches to another authentication method.
            // A new password always gets a new reference, stored before anything else changes: until the
            // configuration is saved, the old settings keep using the old password, and the new password
            // can never be sent to the old server.
            var previousSecret = existing.Authentication.PasswordReference;
            SecretReference? createdSecret = null;
            if (newPassword is { } password)
            {
                createdSecret = await _secretStore.CreateAsync(password, cancellationToken).ConfigureAwait(false);
            }

            orphanedSecret = createdSecret is not null || !usesPassword ? previousSecret : null;
            account = account with
            {
                Authentication = account.Authentication with { PasswordReference = usesPassword ? createdSecret ?? previousSecret : null },
            };

            try
            {
                var accounts = configuration.Accounts.Select(a => a.Id == account.Id ? account : a).ToList();
                if (createdSecret is null && !AccountConnectionPolicy.IsDifferentConnection(existing, account))
                {
                    await SaveAccountsAsync(configuration, accounts, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var differentMailbox = AccountConnectionPolicy.IsDifferentMailbox(existing, account);
                    using var block = await _syncGate.BlockAsync(account.Id, differentMailbox, cancellationToken).ConfigureAwait(false);
                    if (differentMailbox)
                    {
                        // Deleted before the save: if anything fails or the process ends in between, the old mailbox is
                        // simply listed again. The reverse order could leave old cursors and messages for the new one.
                        block.MarkMailboxReset();
                        mailboxReset = true;
                        await _cache.DeleteAccountDataAsync(account.Id, cancellationToken).ConfigureAwait(false);
                        LogMailboxReset(_logger, account.Id);
                    }

                    await SaveAccountsAsync(configuration, accounts, cancellationToken).ConfigureAwait(false);
                    block.MarkConnectionChanged();
                }
            }
            catch (Exception ex) when (createdSecret is not null && ex is not OutOfMemoryException)
            {
                // Do not leave an unreferenced password in the vault.
                await DeleteSecretAfterFailedLinkAsync(account.Id, createdSecret.Value).ConfigureAwait(false);
                throw;
            }
        }
        catch when (mailboxReset)
        {
            // The settings are unchanged but the cache is empty: the workers and the UI must notice.
            RaiseAccountsChanged();
            throw;
        }
        finally
        {
            _configurationLock.Release();
        }

        LogAccountUpdated(_logger, account.Id);
        RaiseAccountsChanged();

        if (orphanedSecret is { } secret)
        {
            // The new configuration no longer references the old password; do not leave it behind.
            try
            {
                await _secretStore.DeleteAsync(secret, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSecretDeleteFailed(_logger, account.Id, ex);
                throw new AccountCleanupException(account.Id, [AccountCleanupStep.DeletePreviousPassword], [ex]);
            }
        }

        return account;
    }

    /// <summary>Credentials stay with the server they belong to, whatever the caller (UI) checked before.</summary>
    private static void EnsureChangeAllowed(AccountSettings existing, AccountSettings edited, bool hasNewPassword)
    {
        if (existing.Protocol != edited.Protocol)
        {
            throw AccountValidator.CreateException(AccountValidationError.ProtocolChangeNotSupported);
        }

        if (AccountConnectionPolicy.ChangesOAuthServer(existing, edited))
        {
            throw AccountValidator.CreateException(AccountValidationError.OAuthServerChangeNotAllowed);
        }

        if (!hasNewPassword && AccountConnectionPolicy.RequiresNewPassword(existing, edited))
        {
            throw AccountValidator.CreateException(AccountValidationError.PasswordRequiredForHostChange);
        }
    }

    public async Task RemoveAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var failedSteps = new List<AccountCleanupStep>();
        var failures = new List<Exception>();

        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var account = FindRequired(configuration, accountId);

            // Cleanup steps run to completion even when one of them fails, and are not cancelled
            // half-way: a partially removed account is worse than a slightly slower removal.
            if (account.Authentication.PasswordReference is { } secret)
            {
                try
                {
                    await _secretStore.DeleteAsync(secret, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogSecretDeleteFailed(_logger, accountId, ex);
                    failedSteps.Add(AccountCleanupStep.DeleteStoredPassword);
                    failures.Add(ex);
                }
            }

            if (account.Authentication.Kind == AuthenticationKind.OAuth2 && _tokenProvider is not null)
            {
                try
                {
                    await _tokenProvider.SignOutAsync(account, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogSignOutFailed(_logger, accountId, ex);
                    failedSteps.Add(AccountCleanupStep.SignOut);
                    failures.Add(ex);
                }
            }

            try
            {
                await _cache.DeleteAccountDataAsync(accountId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogCacheDeleteFailed(_logger, accountId, ex);
                failedSteps.Add(AccountCleanupStep.DeleteCachedData);
                failures.Add(ex);
            }

            try
            {
                await _providers.ReleaseAsync(accountId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogProviderReleaseFailed(_logger, accountId, ex);
                failedSteps.Add(AccountCleanupStep.CloseConnection);
                failures.Add(ex);
            }

            var remaining = configuration.Accounts.Where(a => a.Id != accountId).ToList();
            await SaveAccountsAsync(configuration, remaining, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _configurationLock.Release();
        }

        LogAccountRemoved(_logger, accountId, failedSteps.Count);
        RaiseAccountsChanged();

        if (failures.Count > 0)
        {
            throw new AccountCleanupException(accountId, failedSteps, failures);
        }
    }

    public async Task<AccountSettings> DuplicateAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        AccountSettings copy;
        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var original = FindRequired(configuration, accountId);

            var authentication = original.Authentication with
            {
                PasswordReference = null,
                OAuth = original.Authentication.OAuth is { } oauth ? oauth with { ProviderAccountId = null } : null,
            };

            copy = original with
            {
                Id = AccountId.New(),
                DisplayName = original.DisplayName + CopySuffix,
                Authentication = authentication,

                // A copy without credentials would only produce authentication errors until the user
                // enters them, so credentialed copies start disabled.
                IsEnabled = original.IsEnabled && authentication.Kind == AuthenticationKind.None,
                SortOrder = original.SortOrder + 1,
            };

            var accounts = new List<AccountSettings>(configuration.Accounts.Count + 1);
            foreach (var account in configuration.Accounts)
            {
                // Shift following accounts so the copy is placed directly after the original.
                accounts.Add(account.Id != original.Id && account.SortOrder > original.SortOrder
                    ? account with { SortOrder = account.SortOrder + 1 }
                    : account);
                if (account.Id == original.Id)
                {
                    accounts.Add(copy);
                }
            }

            await SaveAccountsAsync(configuration, accounts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configurationLock.Release();
        }

        LogAccountDuplicated(_logger, accountId, copy.Id);
        RaiseAccountsChanged();
        return copy;
    }

    public async Task SetEnabledAsync(AccountId accountId, bool enabled, CancellationToken cancellationToken)
    {
        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var existing = FindRequired(configuration, accountId);
            if (existing.IsEnabled == enabled)
            {
                return;
            }

            var accounts = configuration.Accounts.Select(a => a.Id == accountId ? a with { IsEnabled = enabled } : a).ToList();
            await SaveAccountsAsync(configuration, accounts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _configurationLock.Release();
        }

        LogAccountEnabledChanged(_logger, accountId, enabled);
        RaiseAccountsChanged();
    }

    public async Task<AccountSettings> SetPasswordAsync(AccountId accountId, ReadOnlyMemory<byte> utf8Password, CancellationToken cancellationToken)
    {
        if (utf8Password.IsEmpty)
        {
            throw AccountValidator.CreateException(AccountValidationError.PasswordEmpty);
        }

        AccountSettings updated;
        await _configurationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _configurationStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var existing = FindRequired(configuration, accountId);
            if (existing.Authentication.Kind is not (AuthenticationKind.Password or AuthenticationKind.AppPassword))
            {
                throw AccountValidator.CreateException(AccountValidationError.PasswordNotApplicable);
            }

            if (existing.Authentication.PasswordReference is { } reference)
            {
                await _secretStore.UpdateAsync(reference, utf8Password, cancellationToken).ConfigureAwait(false);
                updated = existing;
            }
            else
            {
                var created = await _secretStore.CreateAsync(utf8Password, cancellationToken).ConfigureAwait(false);
                updated = existing with { Authentication = existing.Authentication with { PasswordReference = created } };
                var accounts = configuration.Accounts.Select(a => a.Id == accountId ? updated : a).ToList();
                try
                {
                    await SaveAccountsAsync(configuration, accounts, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception saveException) when (saveException is not OutOfMemoryException)
                {
                    // Do not leave an unreferenced password in the vault.
                    await DeleteSecretAfterFailedLinkAsync(accountId, created).ConfigureAwait(false);
                    throw;
                }
            }
        }
        finally
        {
            _configurationLock.Release();
        }

        LogPasswordStored(_logger, accountId);
        RaiseAccountsChanged();
        return updated;
    }

    public void Dispose()
    {
        if (_ownsConfigurationLock)
        {
            _configurationLock.Dispose();
        }
    }

    private static AccountSettings FindRequired(AppConfiguration configuration, AccountId accountId) =>
        configuration.Accounts.FirstOrDefault(a => a.Id == accountId)
        ?? throw new KeyNotFoundException($"Account {accountId} does not exist.");

    private Task SaveAccountsAsync(AppConfiguration configuration, IReadOnlyList<AccountSettings> accounts, CancellationToken cancellationToken) =>
        _configurationStore.SaveAsync(configuration with { Accounts = accounts }, cancellationToken);

    private async Task DeleteSecretAfterFailedLinkAsync(AccountId accountId, SecretReference secret)
    {
        try
        {
            await _secretStore.DeleteAsync(secret, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogSecretDeleteFailed(_logger, accountId, ex);
        }
    }

    private void RaiseAccountsChanged() => SafeEventInvoker.Raise(AccountsChanged, this, _logger, nameof(AccountsChanged));

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} ({Protocol}) added.")]
    private static partial void LogAccountAdded(ILogger logger, AccountId accountId, MailProtocol protocol);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} updated.")]
    private static partial void LogAccountUpdated(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host or login name of account {AccountId} changed: cached mailbox data deleted.")]
    private static partial void LogMailboxReset(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} removed ({FailedCleanupSteps} cleanup step(s) failed).")]
    private static partial void LogAccountRemoved(ILogger logger, AccountId accountId, int failedCleanupSteps);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} duplicated as {CopyId} without credentials.")]
    private static partial void LogAccountDuplicated(ILogger logger, AccountId accountId, AccountId copyId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {AccountId} enabled: {Enabled}.")]
    private static partial void LogAccountEnabledChanged(ILogger logger, AccountId accountId, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password of account {AccountId} stored in the secret store.")]
    private static partial void LogPasswordStored(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting the stored password of account {AccountId} failed.")]
    private static partial void LogSecretDeleteFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Signing out account {AccountId} failed.")]
    private static partial void LogSignOutFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleting cached data of account {AccountId} failed.")]
    private static partial void LogCacheDeleteFailed(ILogger logger, AccountId accountId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing the mail provider of account {AccountId} failed.")]
    private static partial void LogProviderReleaseFailed(ILogger logger, AccountId accountId, Exception exception);
}
