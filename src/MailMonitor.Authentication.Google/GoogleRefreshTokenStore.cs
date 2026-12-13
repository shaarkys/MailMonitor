using System.Security.Cryptography;
using System.Text;
using MailMonitor.Core.Security;

namespace MailMonitor.Authentication.Google;

/// <summary>
/// Keeps Google refresh tokens in <see cref="ISecretStore"/> only (ADR 0005, google.md §7). One
/// secret per grant, i.e. per (registration ID, Google <c>sub</c>), under a reference derived
/// deterministically from both, so several Google accounts never share a secret and no reference has
/// to be persisted in configuration. Every failure of the store propagates as
/// <see cref="SecretStoreException"/> (fail closed); nothing falls back to other storage.
/// </summary>
public sealed class GoogleRefreshTokenStore
{
    private readonly ISecretStore _secretStore;

    public GoogleRefreshTokenStore(ISecretStore secretStore)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        _secretStore = secretStore;
    }

    /// <summary>
    /// Reference under which the refresh token of <paramref name="providerAccountId"/> (Google
    /// <c>sub</c>) for <paramref name="registrationId"/> is stored. Not secret; safe to log.
    /// </summary>
    public static SecretReference GetReference(string registrationId, string providerAccountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerAccountId);

        // google.md §7 names the grant key "google:{registryEntryId}:{sub}". ISecretStore references
        // are "secret:<guid>", so the key is hashed into a stable GUID. Registry IDs are
        // case-insensitive; Google subject identifiers are case-sensitive.
        var key = $"mailmonitor/google-refresh-token/v1\n{registrationId.ToLowerInvariant()}\n{providerAccountId}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var guid = new Guid(hash.AsSpan(0, 16));
        return SecretReference.Parse("secret:" + guid.ToString("N"));
    }

    /// <summary>Stores or atomically replaces the refresh token of the grant.</summary>
    /// <exception cref="SecretStoreException">The store is unavailable or the write failed.</exception>
    public async Task SaveAsync(string registrationId, string providerAccountId, string refreshToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        var bytes = Encoding.UTF8.GetBytes(refreshToken);
        try
        {
            await _secretStore.UpdateAsync(GetReference(registrationId, providerAccountId), bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Reads the refresh token; null when none is stored.</summary>
    /// <exception cref="SecretStoreException">The store is unavailable or locked.</exception>
    public async Task<string?> ReadAsync(string registrationId, string providerAccountId, CancellationToken cancellationToken)
    {
        var bytes = await _secretStore.ReadAsync(GetReference(registrationId, providerAccountId), cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var value = Encoding.UTF8.GetString(bytes);
            return value.Length == 0 ? null : value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Deletes the refresh token. Deleting a missing token is not an error.</summary>
    /// <exception cref="SecretStoreException">The store is unavailable or the delete failed.</exception>
    public Task DeleteAsync(string registrationId, string providerAccountId, CancellationToken cancellationToken) =>
        _secretStore.DeleteAsync(GetReference(registrationId, providerAccountId), cancellationToken);
}
