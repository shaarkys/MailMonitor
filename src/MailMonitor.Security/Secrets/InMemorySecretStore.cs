using System.Collections.Concurrent;
using System.Security.Cryptography;
using MailMonitor.Core.Security;

namespace MailMonitor.Security.Secrets;

/// <summary>
/// VOLATILE secret store that keeps secrets in process memory only. Everything is lost when the
/// process exits. Intended exclusively for tests and demo mode; never register it as the
/// production store. <see cref="GetStatusAsync"/> reports the backend as "memory (volatile)" so
/// the UI can make the non-persistence visible.
/// </summary>
public sealed class InMemorySecretStore : ISecretStore
{
    public const string BackendName = "memory (volatile)";

    private readonly ConcurrentDictionary<string, byte[]> _secrets = new(StringComparer.Ordinal);

    /// <summary>Number of stored secrets (for tests).</summary>
    public int Count => _secrets.Count;

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new SecretStoreStatus(
            SecretStoreAvailability.Available,
            BackendName,
            "Secrets are kept in memory only and are lost when the application exits."));
    }

    public Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotEmpty(secret);
        var reference = SecretReference.New();
        _secrets[SecretReferenceValidator.Canonicalize(reference).CanonicalId] = secret.ToArray();
        return Task.FromResult(reference);
    }

    public Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (id, _) = SecretReferenceValidator.Canonicalize(reference);
        EnsureNotEmpty(secret);
        var copy = secret.ToArray();
        _secrets.AddOrUpdate(
            id,
            copy,
            (_, previous) =>
            {
                CryptographicOperations.ZeroMemory(previous);
                return copy;
            });
        return Task.CompletedTask;
    }

    public Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (id, _) = SecretReferenceValidator.Canonicalize(reference);

        // Return a copy so callers can (and should) clear their buffer without affecting the store.
        return Task.FromResult(_secrets.TryGetValue(id, out var value) ? (byte[]?)value.ToArray() : null);
    }

    public Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (id, _) = SecretReferenceValidator.Canonicalize(reference);
        if (_secrets.TryRemove(id, out var removed))
        {
            CryptographicOperations.ZeroMemory(removed);
        }

        return Task.CompletedTask;
    }

    private static void EnsureNotEmpty(ReadOnlyMemory<byte> secret)
    {
        if (secret.IsEmpty)
        {
            throw new ArgumentException("A secret must not be empty.", nameof(secret));
        }
    }
}
