using System.Globalization;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.Localization;

/// <summary>Culture-aware display formatting. Timestamps are stored in UTC and converted only here.</summary>
internal static class DisplayFormat
{
    /// <summary>Formats a size; empty when unknown, "~" prefix when the provider reported an estimate.</summary>
    public static string Size(long? bytes, bool approximate)
    {
        if (bytes is not { } value || value < 0)
        {
            return string.Empty;
        }

        string text;
        if (value < 1024)
        {
            text = UiCulture.Format(Strings.Size_Bytes, value);
        }
        else if (value < 1024 * 1024)
        {
            text = UiCulture.Format(Strings.Size_Kilobytes, Math.Round(value / 1024d, value < 10 * 1024 ? 1 : 0));
        }
        else if (value < 1024L * 1024 * 1024)
        {
            text = UiCulture.Format(Strings.Size_Megabytes, Math.Round(value / (1024d * 1024), 1));
        }
        else
        {
            text = UiCulture.Format(Strings.Size_Gigabytes, Math.Round(value / (1024d * 1024 * 1024), 1));
        }

        return approximate ? "~" + text : text;
    }

    public static DateTime ToLocal(DateTimeOffset utc, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        return TimeZoneInfo.ConvertTime(utc, timeZone).DateTime;
    }

    /// <summary>Short date and time in the operating-system format; empty for an unknown timestamp.</summary>
    public static string LocalDateTime(DateTimeOffset utc, TimeZoneInfo timeZone) =>
        utc == default ? string.Empty : ToLocal(utc, timeZone).ToString("g", CultureInfo.CurrentCulture);

    public static string LocalDateTime(DateTimeOffset? utc, TimeZoneInfo timeZone) =>
        utc is { } value ? LocalDateTime(value, timeZone) : Strings.Common_Never;

    public static string ConnectionState(AccountConnectionState state) => state switch
    {
        AccountConnectionState.Idle => Strings.State_Idle,
        AccountConnectionState.Synchronizing => Strings.State_Synchronizing,
        AccountConnectionState.Error => Strings.State_Error,
        AccountConnectionState.Paused => Strings.State_Paused,
        AccountConnectionState.Disabled => Strings.State_Disabled,
        _ => Strings.State_Unknown,
    };

    public static string Authentication(AuthenticationStatus status) => status switch
    {
        AuthenticationStatus.Valid => Strings.Auth_Valid,
        AuthenticationStatus.InteractionRequired => Strings.Auth_InteractionRequired,
        AuthenticationStatus.BlockedByPolicy => Strings.Auth_BlockedByPolicy,
        AuthenticationStatus.CredentialStoreUnavailable => Strings.Auth_CredentialStoreUnavailable,
        _ => Strings.Auth_Unknown,
    };

    public static string AccessMode(Core.Accounts.AccessMode mode) =>
        mode == Core.Accounts.AccessMode.Manage ? Strings.AccessMode_Manage : Strings.AccessMode_ReadOnly;

    public static string OperationKind(MessageOperationKind kind) => kind switch
    {
        MessageOperationKind.MarkRead => Strings.Operation_MarkRead,
        MessageOperationKind.MarkUnread => Strings.Operation_MarkUnread,
        MessageOperationKind.Flag => Strings.Operation_Flag,
        MessageOperationKind.Unflag => Strings.Operation_Unflag,
        MessageOperationKind.MoveToTrash => Strings.Operation_MoveToTrash,
        _ => kind.ToString(),
    };

    public static string OperationState(OperationState state) => state switch
    {
        Core.Providers.OperationState.Pending => Strings.OperationState_Pending,
        Core.Providers.OperationState.Confirmed => Strings.OperationState_Confirmed,
        Core.Providers.OperationState.Failed => Strings.OperationState_Failed,
        Core.Providers.OperationState.Ambiguous => Strings.OperationState_Ambiguous,
        Core.Providers.OperationState.Rejected => Strings.OperationState_Rejected,
        _ => state.ToString(),
    };

    /// <summary>"Move to Trash: pending" style text for the Status column; empty without an operation.</summary>
    public static string OperationStatus(MessageOperationKind? kind, OperationState? state) =>
        state is { } s
            ? kind is { } k ? $"{OperationKind(k)}: {OperationState(s)}" : OperationState(s)
            : string.Empty;

    /// <summary>Localized, user-presentable message for a provider error category.</summary>
    public static string ErrorCategory(ProviderErrorCategory category) => category switch
    {
        ProviderErrorCategory.Network => Strings.Error_Category_Network,
        ProviderErrorCategory.TlsFailure => Strings.Error_Category_TlsFailure,
        ProviderErrorCategory.AuthenticationFailed => Strings.Error_Category_AuthenticationFailed,
        ProviderErrorCategory.PolicyBlocked => Strings.Error_Category_PolicyBlocked,
        ProviderErrorCategory.Throttled => Strings.Error_Category_Throttled,
        ProviderErrorCategory.Protocol => Strings.Error_Category_Protocol,
        ProviderErrorCategory.NotFound => Strings.Error_Category_NotFound,
        ProviderErrorCategory.NotSupported => Strings.Error_Category_NotSupported,
        ProviderErrorCategory.LimitExceeded => Strings.Error_Category_LimitExceeded,
        ProviderErrorCategory.CredentialStoreUnavailable => Strings.Error_Category_CredentialStoreUnavailable,
        ProviderErrorCategory.Configuration => Strings.Error_Category_Configuration,
        _ => Strings.Error_Category_Unknown,
    };

    /// <summary>
    /// Localized summary of an account's last error. The stored text is "Category: detail" with an
    /// untranslated detail; only the category is shown to the user. Unrecognized text maps to the
    /// generic "unknown error" message; null or empty yields an empty string.
    /// </summary>
    public static string AccountError(string? lastError)
    {
        if (string.IsNullOrWhiteSpace(lastError))
        {
            return string.Empty;
        }

        return SyncCoordinator.TryParseLastError(lastError, out var category, out _)
            ? ErrorCategory(category)
            : Strings.Error_Category_Unknown;
    }

    /// <summary>
    /// Localized summary followed by the sanitized, untranslated detail as secondary diagnostic text
    /// (diagnostics window and report only).
    /// </summary>
    public static string AccountErrorWithDetail(string? lastError)
    {
        var summary = AccountError(lastError);
        if (summary.Length == 0)
        {
            return summary;
        }

        var detail = SyncCoordinator.TryParseLastError(lastError, out _, out var parsed) ? parsed : lastError!;
        detail = DisplayTextSanitizer.CleanSingleLine(detail, 300);
        return detail.Length == 0 ? summary : UiCulture.Format(Strings.Error_WithDetail, summary, detail);
    }

    /// <summary>Resource key of the localized message for an account validation problem.</summary>
    internal static string ValidationErrorKey(AccountValidationError error) => "AccountValidation_" + error;

    /// <summary>Resource key of the localized description of a failed account cleanup step.</summary>
    internal static string CleanupStepKey(AccountCleanupStep step) => "CleanupStep_" + step;

    /// <summary>Localized message for an account validation problem.</summary>
    public static string ValidationError(AccountValidationError error) =>
        Strings.ResourceManager.GetString(ValidationErrorKey(error), Strings.Culture) ?? Strings.AccountValidation_Other;

    /// <summary>Localized description of a failed account cleanup step.</summary>
    public static string CleanupStep(AccountCleanupStep step) =>
        Strings.ResourceManager.GetString(CleanupStepKey(step), Strings.Culture) ?? Strings.CleanupStep_Other;

    /// <summary>Human-readable capability list (flag names; they are technical terms shown in diagnostics).</summary>
    public static string Capabilities(ProviderCapabilities capabilities) =>
        capabilities == ProviderCapabilities.None
            ? Strings.Common_None
            : string.Join(", ", Enum.GetValues<ProviderCapabilities>()
                .Where(c => c != ProviderCapabilities.None && capabilities.HasFlag(c))
                .Select(c => c.ToString()));
}
