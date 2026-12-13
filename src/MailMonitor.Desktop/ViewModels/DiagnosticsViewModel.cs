using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Platform;
using MailMonitor.Core.Providers;
using MailMonitor.Core.Security;
using MailMonitor.Core.Storage;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Desktop.Services;
using MailMonitor.Infrastructure.Paths;
using MailMonitor.Security.Redaction;
using MailMonitor.Security.Secrets;
using MailMonitor.Security.Text;
using Microsoft.Extensions.Logging;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>One account row of the diagnostics window.</summary>
internal sealed record AccountDiagnosticsRow(
    string Name,
    string State,
    string Authentication,
    string LastAttempt,
    string LastSuccess,
    string NextScheduled,
    string LastError,
    int ConsecutiveFailures,
    string Capabilities,
    string Certificate = "");

/// <summary>
/// Diagnostics: per-account runtime status, cache statistics, versions, secret store and paths. The
/// copyable report is passed through <see cref="SensitiveDataRedactor"/> (e-mail addresses masked,
/// credential-like values removed).
/// </summary>
internal sealed partial class DiagnosticsViewModel : ObservableObject
{
    private readonly IAccountService _accounts;
    private readonly IMailboxCache _cache;
    private readonly IMailProviderRegistry _providers;
    private readonly ISecretStore _secretStore;
    private readonly AppPaths _paths;
    private readonly IPlatformInfo _platform;
    private readonly IClipboardService _clipboard;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public DiagnosticsViewModel(
        IAccountService accounts,
        IMailboxCache cache,
        IMailProviderRegistry providers,
        ISecretStore secretStore,
        AppPaths paths,
        IPlatformInfo platform,
        IClipboardService clipboard,
        TimeProvider timeProvider,
        ILogger<DiagnosticsViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _accounts = accounts;
        _cache = cache;
        _providers = providers;
        _secretStore = secretStore;
        _paths = paths;
        _platform = platform;
        _clipboard = clipboard;
        _time = timeProvider;
        _logger = logger;
        SystemText = CacheText = SecretStoreText = PathsText = StatusText = string.Empty;
    }

    public ObservableCollection<AccountDiagnosticsRow> Accounts { get; } = [];

    [ObservableProperty]
    public partial string SystemText { get; set; }

    [ObservableProperty]
    public partial string CacheText { get; set; }

    [ObservableProperty]
    public partial string SecretStoreText { get; set; }

    [ObservableProperty]
    public partial string PathsText { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var zone = _time.LocalTimeZone;
        Accounts.Clear();
        try
        {
            foreach (var account in await _accounts.GetAccountsAsync(CancellationToken.None).ConfigureAwait(true))
            {
                var status = await _cache.GetStatusAsync(account.Id, CancellationToken.None).ConfigureAwait(true)
                    ?? new AccountRuntimeStatus { AccountId = account.Id };
                Accounts.Add(new AccountDiagnosticsRow(
                    DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100),
                    account.IsEnabled ? DisplayFormat.ConnectionState(status.State) : DisplayFormat.ConnectionState(AccountConnectionState.Disabled),
                    DisplayFormat.Authentication(status.Authentication),
                    DisplayFormat.LocalDateTime(status.LastAttemptUtc, zone),
                    DisplayFormat.LocalDateTime(status.LastSuccessUtc, zone),
                    DisplayFormat.LocalDateTime(status.NextScheduledUtc, zone),
                    DisplayFormat.AccountErrorWithDetail(status.LastError),
                    status.ConsecutiveFailures,
                    DisplayFormat.Capabilities(CapabilitiesOf(account)),
                    RejectedCertificate(status.LastError)));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticsLog.Failed(_logger, "accounts", ex.GetType().Name);
            StatusText = Strings.Diagnostics_LoadFailed;
        }

        SystemText = string.Join(Environment.NewLine,
            UiCulture.Format(Strings.Diagnostics_AppVersion, ProductInfo.ProductName, ProductInfo.Version),
            UiCulture.Format(Strings.Diagnostics_Os, _platform.OperatingSystem, _platform.Architecture),
            UiCulture.Format(Strings.Diagnostics_Runtime, RuntimeInformation.FrameworkDescription),
            UiCulture.Format(Strings.Diagnostics_Avalonia, ProductInfo.AvaloniaVersion),
            UiCulture.Format(Strings.Diagnostics_Tray, _platform.SupportsTrayIcon ? Strings.Common_Yes : Strings.Common_No),
            UiCulture.Format(Strings.Diagnostics_Portable, _paths.IsPortable ? Strings.Common_Yes : Strings.Common_No));

        try
        {
            var statistics = await _cache.GetStatisticsAsync(CancellationToken.None).ConfigureAwait(true);
            CacheText = UiCulture.Format(
                Strings.Diagnostics_Cache,
                statistics.MessageCount,
                DisplayFormat.Size(statistics.DatabaseSizeBytes, approximate: false),
                statistics.SchemaVersion,
                statistics.SqliteVersion);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticsLog.Failed(_logger, "cache", ex.GetType().Name);
            CacheText = Strings.Diagnostics_Unavailable;
        }

        try
        {
            var status = await _secretStore.GetStatusAsync(CancellationToken.None).ConfigureAwait(true);
            SecretStoreText = DescribeSecretStore(status);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticsLog.Failed(_logger, "secret store", ex.GetType().Name);
            SecretStoreText = Strings.Diagnostics_Unavailable;
        }

        PathsText = string.Join(Environment.NewLine,
            UiCulture.Format(Strings.Diagnostics_ConfigDir, _paths.ConfigDirectory),
            UiCulture.Format(Strings.Diagnostics_DataDir, _paths.DataDirectory),
            UiCulture.Format(Strings.Diagnostics_LogDir, _paths.LogDirectory));
    }

    /// <summary>
    /// Localized secret-store summary: backend and availability, a localized explanation, and the
    /// store's own (English, technical) detail on a separate, clearly marked line.
    /// </summary>
    internal static string DescribeSecretStore(SecretStoreStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var isMemory = string.Equals(status.BackendName, InMemorySecretStore.BackendName, StringComparison.Ordinal);
        var backend = isMemory
            ? Strings.SecretStore_Backend_Memory
            : status.BackendName switch
            {
                "Windows DPAPI (current user)" => Strings.SecretStore_Backend_Dpapi,
                "unsupported platform" => Strings.SecretStore_Backend_Unsupported,
                _ => DisplayTextSanitizer.CleanSingleLine(status.BackendName, 100),
            };
        var availability = status.Availability switch
        {
            SecretStoreAvailability.Available => Strings.SecretStore_Available,
            SecretStoreAvailability.Locked => Strings.SecretStore_Locked,
            _ => Strings.SecretStore_Unavailable,
        };

        var lines = new List<string> { UiCulture.Format(Strings.Diagnostics_SecretStore, backend, availability) };
        var explanation = isMemory
            ? Strings.SecretStore_Explain_Memory
            : status.Availability switch
            {
                SecretStoreAvailability.Locked => Strings.SecretStore_Explain_Locked,
                SecretStoreAvailability.Unavailable => Strings.SecretStore_Explain_Unavailable,
                _ => null,
            };
        if (explanation is not null)
        {
            lines.Add(explanation);
        }

        // The in-memory store's detail only repeats the localized explanation.
        var detail = isMemory ? string.Empty : DisplayTextSanitizer.CleanSingleLine(status.Detail, 300);
        if (detail.Length > 0)
        {
            lines.Add(UiCulture.Format(Strings.Diagnostics_TechnicalDetail, detail));
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Plain-text report of everything shown (before redaction).</summary>
    internal string BuildReport()
    {
        var report = new StringBuilder();
        report.AppendLine(UiCulture.Format(
            Strings.Diagnostics_ReportHeader,
            ProductInfo.ProductName,
            _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
        report.AppendLine(SystemText).AppendLine();
        report.AppendLine(CacheText).AppendLine(SecretStoreText).AppendLine();
        foreach (var row in Accounts)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"[{row.Name}] {row.State}; {row.Authentication}");
            report.AppendLine(CultureInfo.InvariantCulture, $"  {Strings.Diagnostics_Column_LastAttempt}: {row.LastAttempt}; {Strings.Diagnostics_Column_LastSuccess}: {row.LastSuccess}; {Strings.Diagnostics_Column_NextScheduled}: {row.NextScheduled}");
            report.AppendLine(CultureInfo.InvariantCulture, $"  {Strings.Diagnostics_Column_Failures}: {row.ConsecutiveFailures}; {Strings.Diagnostics_Column_LastError}: {row.LastError}");
            report.AppendLine(CultureInfo.InvariantCulture, $"  {Strings.Diagnostics_Column_Capabilities}: {row.Capabilities}");
            if (row.Certificate.Length > 0)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"  {row.Certificate}");
            }
        }

        report.AppendLine().AppendLine(PathsText);
        return report.ToString();
    }

    /// <summary>
    /// The report as it is copied: user-profile paths (which contain the OS account name) are replaced
    /// by environment-variable placeholders, then credentials and e-mail addresses are redacted.
    /// </summary>
    internal string BuildSanitizedReport() => SensitiveDataRedactor.Redact(AbbreviateUserPaths(BuildReport(), UserPathPlaceholders()));

    /// <summary>
    /// Replaces every occurrence of a known per-user directory with its placeholder. The most specific
    /// (longest) directory wins, so "%LOCALAPPDATA%" is used rather than "%USERPROFILE%\AppData\Local".
    /// </summary>
    internal static string AbbreviateUserPaths(string text, IEnumerable<KeyValuePair<string, string>> placeholders)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(placeholders);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (directory, placeholder) in placeholders
                     .Where(p => !string.IsNullOrWhiteSpace(p.Key) && Path.TrimEndingDirectorySeparator(p.Key).Length > 3)
                     .OrderByDescending(p => p.Key.Length))
        {
            text = text.Replace(Path.TrimEndingDirectorySeparator(directory), placeholder, comparison);
        }

        return text;
    }

    private static List<KeyValuePair<string, string>> UserPathPlaceholders()
    {
        var windows = OperatingSystem.IsWindows();
        return
        [
            new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), windows ? "%LOCALAPPDATA%" : "~/.local/share"),
            new(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), windows ? "%APPDATA%" : "~/.config"),
            new(Path.GetTempPath(), windows ? "%TEMP%" : "$TMPDIR"),
            new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), windows ? "%USERPROFILE%" : "~"),
        ];
    }

    [RelayCommand]
    private async Task CopyReportAsync()
    {
        try
        {
            await _clipboard.SetTextAsync(BuildSanitizedReport()).ConfigureAwait(true);
            StatusText = Strings.Diagnostics_Copied;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticsLog.Failed(_logger, "clipboard", ex.GetType().Name);
            StatusText = Strings.Status_ClipboardFailed;
        }
    }

    /// <summary>
    /// Identifying data of the certificate rejected by the last failed synchronization, or empty when the last
    /// error was not a certificate failure (or its stored, length-limited detail no longer contains the data).
    /// </summary>
    internal static string RejectedCertificate(string? lastError)
    {
        if (!SyncCoordinator.TryParseLastError(lastError, out var category, out var detail)
            || category != ProviderErrorCategory.TlsFailure
            || !TlsFailureDetails.TryParse(detail, out var certificate)
            || certificate is null)
        {
            return string.Empty;
        }

        return UiCulture.Format(
            Strings.Diagnostics_Certificate,
            certificate.Subject,
            certificate.Issuer,
            certificate.ValidFrom,
            certificate.ValidTo,
            certificate.Fingerprint);
    }

    private ProviderCapabilities CapabilitiesOf(AccountSettings account)
    {
        try
        {
            using var lease = _providers.AcquireProvider(account);
            return lease.Provider.Capabilities;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or MailProviderException or ObjectDisposedException)
        {
            DiagnosticsLog.Failed(_logger, "provider", ex.GetType().Name);
            return ProviderCapabilities.None;
        }
    }
}

internal static partial class DiagnosticsLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Diagnostics: reading {Area} failed ({ErrorType})")]
    public static partial void Failed(ILogger logger, string area, string errorType);
}
