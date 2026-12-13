using System.Security.Cryptography;
using System.Text;
using MailMonitor.Application.Configuration;
using MailMonitor.Core.Authentication;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Security;
using MailMonitor.Infrastructure.OAuth;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// User-defined (advanced mode) OAuth registrations: kept in <see cref="AppConfiguration.CustomOAuthRegistrations"/>
/// without their client secret (the configuration store drops secrets on save). A Google desktop "client secret", which
/// Google requires but does not treat as confidential, is kept in the OS-protected <see cref="ISecretStore"/> under a
/// reference derived from the registration identifier and merged into the registry in memory only. Every change is
/// saved under the shared <see cref="ConfigurationWriteGate"/> and reloads the registry, so it takes effect without a
/// restart.
/// </summary>
internal sealed partial class OAuthRegistrationStore
{
    private readonly IConfigurationStore _store;
    private readonly ConfigurationWriteGate _gate;
    private readonly ISecretStore _secrets;
    private readonly OAuthProviderRegistry _registry;
    private readonly ILogger<OAuthRegistrationStore> _logger;

    public OAuthRegistrationStore(
        IConfigurationStore store,
        ConfigurationWriteGate gate,
        ISecretStore secrets,
        OAuthProviderRegistry registry,
        ILogger<OAuthRegistrationStore> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _gate = gate;
        _secrets = secrets;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>Raised (on the saving thread) after the registry was reloaded with changed user registrations.</summary>
    public event EventHandler? Changed;

    /// <summary>The registry the store reloads (current registrations and their origins).</summary>
    public OAuthProviderRegistry Registry => _registry;

    /// <summary>Reference of the client secret of user registration <paramref name="registrationId"/>. Not secret.</summary>
    public static SecretReference ClientSecretReference(string registrationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("mailmonitor/oauth-client-secret/v1\n" + registrationId.ToLowerInvariant()));
        return SecretReference.Parse("secret:" + new Guid(hash.AsSpan(0, 16)).ToString("N"));
    }

    /// <summary>The user registrations as stored in the configuration (without client secrets).</summary>
    public async Task<IReadOnlyList<OAuthProviderRegistration>> GetUserRegistrationsAsync(CancellationToken cancellationToken)
    {
        var configuration = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return configuration.CustomOAuthRegistrations;
    }

    /// <summary>Whether a client secret is stored for <paramref name="registrationId"/>. False when the store cannot be read.</summary>
    public async Task<bool> HasClientSecretAsync(string registrationId, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await _secrets.ReadAsync(ClientSecretReference(registrationId), cancellationToken).ConfigureAwait(false);
            if (bytes is null)
            {
                return false;
            }

            CryptographicOperations.ZeroMemory(bytes);
            return true;
        }
        catch (SecretStoreException ex)
        {
            LogSecretReadFailed(_logger, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Rebuilds the registry from <paramref name="configuration"/>, with the stored client secrets of user
    /// registrations merged in memory. A secret that cannot be read is left out (logged); the registration stays.
    /// </summary>
    public async Task ReloadRegistryAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var merged = new List<OAuthProviderRegistration>(configuration.CustomOAuthRegistrations.Count);
        foreach (var registration in configuration.CustomOAuthRegistrations)
        {
            if (registration is null || string.IsNullOrWhiteSpace(registration.Id))
            {
                continue;
            }

            merged.Add(registration with { ClientSecret = await ReadClientSecretAsync(registration.Id, cancellationToken).ConfigureAwait(false) });
        }

        _registry.Reload(configuration with { CustomOAuthRegistrations = merged });
    }

    /// <summary>
    /// Adds or replaces the user registration with <paramref name="registration"/>'s identifier and reloads the
    /// registry. <paramref name="clientSecret"/>: null keeps a stored secret, an empty string deletes it, any other value
    /// replaces it. The secret is written before the configuration (fail closed: when the secret store fails nothing is
    /// saved). Returns the registration as stored.
    /// </summary>
    /// <exception cref="SecretStoreException">The client secret could not be stored.</exception>
    public async Task<OAuthProviderRegistration> SaveAsync(OAuthProviderRegistration registration, string? clientSecret, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var stored = registration with { ClientSecret = null, IsBuiltIn = false };
        if (clientSecret is { Length: > 0 })
        {
            var bytes = Encoding.UTF8.GetBytes(clientSecret);
            try
            {
                await _secrets.UpdateAsync(ClientSecretReference(stored.Id), bytes, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        else if (clientSecret is not null)
        {
            await _secrets.DeleteAsync(ClientSecretReference(stored.Id), cancellationToken).ConfigureAwait(false);
        }

        await UpdateAsync(
            registrations =>
            {
                var list = registrations.Where(r => !string.Equals(r.Id, stored.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                var index = registrations.ToList().FindIndex(r => string.Equals(r.Id, stored.Id, StringComparison.OrdinalIgnoreCase));
                list.Insert(index < 0 ? list.Count : Math.Min(index, list.Count), stored);
                return list;
            },
            cancellationToken).ConfigureAwait(false);
        LogSaved(_logger, stored.Id);
        return stored;
    }

    /// <summary>Removes the user registration and its stored client secret, then reloads the registry.</summary>
    public async Task RemoveAsync(string registrationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        await UpdateAsync(
            registrations => [.. registrations.Where(r => !string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase))],
            cancellationToken).ConfigureAwait(false);
        try
        {
            await _secrets.DeleteAsync(ClientSecretReference(registrationId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (SecretStoreException ex)
        {
            // The registration is gone; an orphaned non-confidential client secret is only logged.
            LogSecretDeleteFailed(_logger, ex.GetType().Name);
        }

        LogRemoved(_logger, registrationId);
    }

    private async Task UpdateAsync(Func<IReadOnlyList<OAuthProviderRegistration>, IReadOnlyList<OAuthProviderRegistration>> change, CancellationToken cancellationToken)
    {
        AppConfiguration saved;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            saved = current with { CustomOAuthRegistrations = change(current.CustomOAuthRegistrations) };
            await _store.SaveAsync(saved, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await ReloadRegistryAsync(saved, CancellationToken.None).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<string?> ReadClientSecretAsync(string registrationId, CancellationToken cancellationToken)
    {
        byte[]? bytes;
        try
        {
            bytes = await _secrets.ReadAsync(ClientSecretReference(registrationId), cancellationToken).ConfigureAwait(false);
        }
        catch (SecretStoreException ex)
        {
            LogSecretReadFailed(_logger, ex.GetType().Name);
            return null;
        }

        if (bytes is null)
        {
            return null;
        }

        try
        {
            return bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Advanced OAuth registration {RegistrationId} saved")]
    private static partial void LogSaved(ILogger logger, string registrationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Advanced OAuth registration {RegistrationId} removed")]
    private static partial void LogRemoved(ILogger logger, string registrationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading an advanced OAuth registration's client secret failed ({ErrorType}); it is left out")]
    private static partial void LogSecretReadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting a removed OAuth registration's client secret failed ({ErrorType})")]
    private static partial void LogSecretDeleteFailed(ILogger logger, string errorType);
}
