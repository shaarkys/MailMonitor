namespace MailMonitor.Authentication.Microsoft;

/// <summary>Configuration of the Microsoft (MSAL.NET) sign-in client.</summary>
public sealed class MicrosoftAuthenticationOptions
{
    /// <summary>
    /// Absolute directory for the OS-protected MSAL token cache files (Windows: DPAPI-encrypted file per client ID;
    /// macOS/Linux use the Keychain / Secret Service and keep only a lock file here). Normally
    /// <c>AppPaths.SecretsDirectory</c>; when null, <see cref="ServiceCollectionExtensions.AddMailMonitorAuthentication"/>
    /// uses the secrets directory of the registered <c>SecretStoreOptions</c>.
    /// </summary>
    public string? CacheDirectory { get; set; }

    /// <summary>Product name: WAM window title and macOS Keychain service prefix.</summary>
    public string ApplicationName { get; set; } = "MailMonitor";

    /// <summary>Reverse-DNS application ID: Linux Secret Service schema prefix.</summary>
    public string ApplicationId { get; set; } = "app.mailmonitor";

    /// <summary>
    /// Use the Windows Web Account Manager (WAM) broker on Windows. MSAL falls back to the system browser where WAM is
    /// unavailable (Windows before 10 1703 / Server 2019). Off only for diagnostics.
    /// </summary>
    public bool UseWindowsBroker { get; set; } = true;

    /// <summary>
    /// Upper bound for one interactive sign-in. MSAL cannot detect a closed browser tab, so the loopback flow is
    /// abandoned after this time (microsoft.md §4.2) and reported as cancelled.
    /// </summary>
    public TimeSpan InteractiveTimeout { get; set; } = TimeSpan.FromMinutes(10);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(CacheDirectory) || !Path.IsPathFullyQualified(CacheDirectory))
        {
            throw new InvalidOperationException("The Microsoft token cache directory must be an absolute path.");
        }

        if (string.IsNullOrWhiteSpace(ApplicationName) || ApplicationName.Length > 64 || ApplicationName.Any(char.IsControl))
        {
            throw new InvalidOperationException("ApplicationName must be 1-64 printable characters.");
        }

        if (string.IsNullOrWhiteSpace(ApplicationId) || ApplicationId.Length > 128
            || !ApplicationId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            throw new InvalidOperationException("ApplicationId must be 1-128 characters of [A-Za-z0-9._-].");
        }

        if (InteractiveTimeout <= TimeSpan.Zero || InteractiveTimeout > TimeSpan.FromHours(1))
        {
            throw new InvalidOperationException("InteractiveTimeout must be between zero and one hour.");
        }
    }
}
