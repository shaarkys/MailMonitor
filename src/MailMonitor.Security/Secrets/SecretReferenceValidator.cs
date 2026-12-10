using System.Globalization;
using MailMonitor.Core.Security;

namespace MailMonitor.Security.Secrets;

/// <summary>
/// Validates <see cref="SecretReference"/> values before they are turned into storage item names.
/// Only the canonical "secret:&lt;32 lowercase hex&gt;" form reaches a backend, so a crafted reference
/// (for example a default struct or a tampered config value) can never address a path outside
/// the secrets directory or a foreign keychain item.
/// </summary>
internal static class SecretReferenceValidator
{
    private const string Prefix = "secret:";

    /// <summary>Returns the canonical identifier and its 32-character hex item name.</summary>
    /// <exception cref="ArgumentException">The reference is not well-formed.</exception>
    public static (string CanonicalId, string ItemName) Canonicalize(SecretReference reference)
    {
        var id = reference.Id;
        if (!SecretReference.TryParse(id, out _))
        {
            throw new ArgumentException("The secret reference is not well-formed.", nameof(reference));
        }

        var guid = Guid.ParseExact(id.AsSpan(Prefix.Length), "N");
        var itemName = guid.ToString("N", CultureInfo.InvariantCulture);
        return (Prefix + itemName, itemName);
    }
}
