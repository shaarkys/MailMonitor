namespace MailMonitor.Infrastructure.Paths;

/// <summary>
/// Portable mode could not restrict its data directory to the current user (for example on a FAT or exFAT
/// volume, or when changing the access control list was denied). The application refuses to start in that
/// state, because configuration, cache, logs and secret-store files would be readable by other users.
/// The message names no secrets; <see cref="DirectoryPath"/> is the affected directory.
/// </summary>
public sealed class PortableDataProtectionException : IOException
{
    public PortableDataProtectionException()
        : this("The portable data directory cannot be restricted to the current user.")
    {
    }

    public PortableDataProtectionException(string message)
        : base(message)
    {
    }

    public PortableDataProtectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The directory whose access control list could not be applied.</summary>
    public string DirectoryPath { get; init; } = string.Empty;
}
