namespace MailMonitor.Core.Configuration;

/// <summary>Raised when the configuration was written by a newer, incompatible application version.</summary>
public sealed class UnsupportedConfigurationVersionException : Exception
{
    public UnsupportedConfigurationVersionException(int foundVersion, int supportedVersion)
        : base($"Configuration schema version {foundVersion} is newer than the supported version {supportedVersion}.")
    {
        FoundVersion = foundVersion;
        SupportedVersion = supportedVersion;
    }

    public UnsupportedConfigurationVersionException() : this(0, AppConfiguration.CurrentSchemaVersion) { }

    public UnsupportedConfigurationVersionException(string message) : base(message) { }

    public UnsupportedConfigurationVersionException(string message, Exception innerException) : base(message, innerException) { }

    public int FoundVersion { get; }

    public int SupportedVersion { get; }
}

/// <summary>
/// Loads and saves <see cref="AppConfiguration"/>. Implementations write atomically, keep a backup
/// of the previous file, migrate older schema versions forward, and refuse to overwrite a file
/// written by a newer schema version (spec section 17).
/// </summary>
public interface IConfigurationStore
{
    /// <summary>Loads the configuration; returns defaults when no file exists yet.</summary>
    /// <exception cref="UnsupportedConfigurationVersionException">The file was written by a newer version.</exception>
    Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken);
}
