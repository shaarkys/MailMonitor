namespace MailMonitor.Security.Secrets;

/// <summary>Configuration of <see cref="OsSecretStore"/>. The product name is configurable (spec: provisional name).</summary>
public sealed record SecretStoreOptions
{
    /// <summary>Product name; used for the macOS Keychain service ("&lt;ApplicationName&gt;.Secrets") and item labels.</summary>
    public string ApplicationName { get; init; } = "MailMonitor";

    /// <summary>Reverse-DNS-style application ID; used for the Linux Secret Service schema ("&lt;ApplicationId&gt;.secrets").</summary>
    public string ApplicationId { get; init; } = "app.mailmonitor";

    /// <summary>
    /// Directory for DPAPI-encrypted secret files on Windows (one "&lt;id&gt;.bin" per secret). Should be
    /// a per-user, non-roaming location such as %LOCALAPPDATA%\&lt;Product&gt;\secrets.
    /// </summary>
    public required string SecretsDirectory { get; init; }

    /// <summary>How long a <see cref="OsSecretStore.GetStatusAsync"/> probe result is reused.</summary>
    public TimeSpan StatusCacheDuration { get; init; } = TimeSpan.FromMinutes(2);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApplicationName) || ApplicationName.Length > 64 || ApplicationName.Any(c => char.IsControl(c)))
        {
            throw new ArgumentException("ApplicationName must be 1-64 printable characters.", nameof(ApplicationName));
        }

        if (string.IsNullOrWhiteSpace(ApplicationId)
            || ApplicationId.Length > 128
            || !ApplicationId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            throw new ArgumentException("ApplicationId must be 1-128 characters of [A-Za-z0-9._-].", nameof(ApplicationId));
        }

        if (string.IsNullOrWhiteSpace(SecretsDirectory) || !Path.IsPathFullyQualified(SecretsDirectory))
        {
            throw new ArgumentException("SecretsDirectory must be an absolute path.", nameof(SecretsDirectory));
        }

        if (StatusCacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(StatusCacheDuration), "StatusCacheDuration must not be negative.");
        }
    }
}
