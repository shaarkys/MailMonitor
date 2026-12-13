using System.Globalization;
using MailMonitor.Application.Abstractions;
using MailMonitor.Application.Accounts;
using MailMonitor.Application.Sync;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.Localization;

/// <summary>Culture-aware display formatting. Timestamps are stored in UTC and converted only here.</summary>
internal static class DisplayFormat
{
    /// <summary>
    /// Formats a size; empty when unknown, "~" prefix when the provider reported an estimate. The number follows the
    /// formatting locale and the unit the UI language, like every other number in the app.
    /// </summary>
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

        // A no-break space keeps the number and its unit together when the text wraps (attachment list, side panels).
        text = text.Replace(' ', '\u00A0');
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

    public static string Protocol(MailProtocol protocol) => protocol switch
    {
        MailProtocol.Imap => Strings.Protocol_Imap,
        MailProtocol.Pop3 => Strings.Protocol_Pop3,
        MailProtocol.MicrosoftGraph => Strings.Protocol_MicrosoftGraph,
        MailProtocol.GmailApi => Strings.Protocol_GmailApi,
        MailProtocol.Mock => Strings.Protocol_Mock,
        _ => Strings.State_Unknown,
    };

    public static string TransportSecurity(TransportSecurity security) => security switch
    {
        Core.Accounts.TransportSecurity.ImplicitTls => Strings.Security_ImplicitTls,
        Core.Accounts.TransportSecurity.StartTlsRequired => Strings.Security_StartTls,
        _ => Strings.State_Unknown,
    };

    public static string AuthenticationKind(AuthenticationKind kind) => kind switch
    {
        Core.Accounts.AuthenticationKind.Password => Strings.AuthKind_Password,
        Core.Accounts.AuthenticationKind.AppPassword => Strings.AuthKind_AppPassword,
        Core.Accounts.AuthenticationKind.OAuth2 => Strings.AuthKind_OAuth2,
        _ => Strings.AuthKind_None,
    };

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
        MessageOperationKind.DeletePermanently => Strings.Operation_DeletePermanently,
        MessageOperationKind.RestoreFromTrash => Strings.Operation_RestoreFromTrash,
        MessageOperationKind.Archive => Strings.Operation_Archive,
        MessageOperationKind.ReportSpam => Strings.Operation_ReportSpam,
        MessageOperationKind.MoveToFolder => Strings.Operation_MoveToFolder,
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

    /// <summary>Resource key of the localized text of an import notice code.</summary>
    internal static string ImportNoticeKey(string code) => "Import_Notice_" + code;

    /// <summary>
    /// Localized import notice: the text of its code, followed by the (sanitized, shortened) argument and the source line
    /// when present. Unknown codes fall back to a generic text; the argument is never interpreted.
    /// </summary>
    public static string ImportNotice(Core.Import.ImportNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var text = Strings.ResourceManager.GetString(ImportNoticeKey(notice.Code), Strings.Culture) ?? Strings.Import_Notice_Other;
        var argument = string.IsNullOrWhiteSpace(notice.Argument) ? null : DisplayTextSanitizer.CleanSingleLine(notice.Argument, 80);
        if (!string.IsNullOrEmpty(argument))
        {
            text = UiCulture.Format(Strings.Import_Notice_WithArgument, text, argument);
        }

        return notice.Line is { } line and > 0 ? UiCulture.Format(Strings.Import_Notice_WithLine, text, line) : text;
    }

    /// <summary>Human-readable capability list (flag names; they are technical terms shown in diagnostics).</summary>
    public static string Capabilities(ProviderCapabilities capabilities) =>
        capabilities == ProviderCapabilities.None
            ? Strings.Common_None
            : string.Join(", ", Enum.GetValues<ProviderCapabilities>()
                .Where(c => c != ProviderCapabilities.None && capabilities.HasFlag(c))
                .Select(c => c.ToString()));

    /// <summary>Localized provenance of a discovered configuration.</summary>
    public static string DiscoverySource(DiscoverySource source) => source switch
    {
        Core.AccountSetup.DiscoverySource.BuiltInPreset => Strings.DiscoverySource_BuiltInPreset,
        Core.AccountSetup.DiscoverySource.OAuthRegistry => Strings.DiscoverySource_OAuthRegistry,
        Core.AccountSetup.DiscoverySource.DomainAutoconfig => Strings.DiscoverySource_DomainAutoconfig,
        Core.AccountSetup.DiscoverySource.WellKnownAutoconfig => Strings.DiscoverySource_WellKnownAutoconfig,
        Core.AccountSetup.DiscoverySource.MxHeuristic => Strings.DiscoverySource_MxHeuristic,
        Core.AccountSetup.DiscoverySource.Ispdb => Strings.DiscoverySource_Ispdb,
        Core.AccountSetup.DiscoverySource.Guess => Strings.DiscoverySource_Guess,
        _ => Strings.State_Unknown,
    };

    /// <summary>Localized outcome of a discovery step.</summary>
    public static string DiscoveryOutcome(DiscoveryStepOutcome outcome) => outcome switch
    {
        DiscoveryStepOutcome.Found => Strings.DiscoveryOutcome_Found,
        DiscoveryStepOutcome.NotFound => Strings.DiscoveryOutcome_NotFound,
        DiscoveryStepOutcome.Failed => Strings.DiscoveryOutcome_Failed,
        DiscoveryStepOutcome.TimedOut => Strings.DiscoveryOutcome_TimedOut,
        DiscoveryStepOutcome.Skipped => Strings.DiscoveryOutcome_Skipped,
        DiscoveryStepOutcome.Rejected => Strings.DiscoveryOutcome_Rejected,
        _ => Strings.State_Unknown,
    };

    /// <summary>One line of the discovery transparency log: "source – target: outcome". The target is a domain or URL, never the address.</summary>
    public static string DiscoveryStep(DiscoveryStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var target = DisplayTextSanitizer.CleanSingleLine(step.Target, 200);
        return UiCulture.Format(Strings.Wizard_LogLine, DiscoverySource(step.Source), target, DiscoveryOutcome(step.Outcome));
    }
}
