namespace MailMonitor.Core.Security;

/// <summary>
/// Opaque, non-secret handle to a secret held by an <see cref="ISecretStore"/>. Configuration
/// files contain only these references, never passwords or tokens (spec section 11).
/// </summary>
public readonly record struct SecretReference
{
    private const string Prefix = "secret:";

    private SecretReference(string id) => Id = id;

    /// <summary>Opaque identifier, e.g. "secret:3f2a...". Safe to log and persist.</summary>
    public string Id { get; }

    public static SecretReference New() => new(Prefix + Guid.NewGuid().ToString("N"));

    public static bool TryParse(string? value, out SecretReference reference)
    {
        if (value is not null
            && value.StartsWith(Prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(value.AsSpan(Prefix.Length), "N", out _))
        {
            reference = new SecretReference(value);
            return true;
        }

        reference = default;
        return false;
    }

    public static SecretReference Parse(string value) =>
        TryParse(value, out var r) ? r : throw new FormatException("Invalid secret reference format.");

    public override string ToString() => Id ?? string.Empty;
}
