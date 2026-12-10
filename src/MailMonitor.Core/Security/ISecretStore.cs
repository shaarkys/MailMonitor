namespace MailMonitor.Core.Security;

/// <summary>Availability of the backing credential vault.</summary>
public enum SecretStoreAvailability
{
    Available = 0,

    /// <summary>No OS vault is usable (e.g. no Secret Service on Linux). Persistent storage fails closed.</summary>
    Unavailable = 1,

    /// <summary>An encrypted portable vault exists but is locked; secrets cannot be read until unlocked.</summary>
    Locked = 2,
}

public sealed record SecretStoreStatus(SecretStoreAvailability Availability, string BackendName, string? Detail);

/// <summary>Raised when a secret operation cannot be completed securely. Never contains secret material.</summary>
public sealed class SecretStoreException : Exception
{
    public SecretStoreException(string message) : base(message) { }

    public SecretStoreException(string message, Exception innerException) : base(message, innerException) { }

    public SecretStoreException() { }
}

/// <summary>
/// Persistent store for passwords and non-MSAL tokens, backed by an OS-protected vault
/// (DPAPI / Keychain / Secret Service) or an explicitly unlocked encrypted vault.
/// Implementations must fail closed and must never fall back to plaintext storage.
/// </summary>
public interface ISecretStore
{
    /// <summary>Checks that the backend can actually persist and read secrets (write-read-delete probe).</summary>
    Task<SecretStoreStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="secret"/> under a new reference.</summary>
    /// <exception cref="SecretStoreException">The backend is unavailable or the write failed.</exception>
    Task<SecretReference> CreateAsync(ReadOnlyMemory<byte> secret, CancellationToken cancellationToken);

    /// <summary>Replaces the secret stored under an existing reference.</summary>
    Task UpdateAsync(SecretReference reference, ReadOnlyMemory<byte> secret, CancellationToken cancellationToken);

    /// <summary>Reads a secret; returns null if the reference does not exist. Callers should clear the buffer after use.</summary>
    Task<byte[]?> ReadAsync(SecretReference reference, CancellationToken cancellationToken);

    /// <summary>Deletes a secret. Deleting a missing reference is not an error.</summary>
    Task DeleteAsync(SecretReference reference, CancellationToken cancellationToken);
}
