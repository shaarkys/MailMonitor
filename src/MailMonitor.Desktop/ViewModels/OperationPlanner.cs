using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>
/// Whether a message operation may run on the current selection, and why not. An allowed operation may carry a
/// <see cref="Note"/> that the tooltip adds (for example "marked in this app only" for POP3).
/// </summary>
internal sealed record OperationAvailability(bool IsAllowed, string? Reason, string? Note = null)
{
    public static OperationAvailability Allowed { get; } = new(true, null);

    public static OperationAvailability Denied(string reason) => new(false, reason);

    /// <summary>The tooltip of a command: the reason when denied, else the default tip with the note, if any.</summary>
    public string Describe(string defaultTip) => !IsAllowed
        ? Reason ?? defaultTip
        : Note is { Length: > 0 } note ? defaultTip + Environment.NewLine + note : defaultTip;
}

/// <summary>
/// Pure planning of user-initiated message operations. A request never spans accounts: the selection
/// is split into one request per account, in the order the accounts first appear in the selection.
/// </summary>
internal static class OperationPlanner
{
    public static OperationAvailability Evaluate(
        IReadOnlyCollection<MessageKey> selection,
        MessageOperationKind kind,
        Func<AccountId, AccountSettings?> findAccount,
        Func<AccountSettings, ProviderCapabilities> capabilitiesOf)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(findAccount);
        ArgumentNullException.ThrowIfNull(capabilitiesOf);

        if (selection.Count == 0)
        {
            return OperationAvailability.Denied(Strings.Reason_NoSelection);
        }

        if (kind is MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread)
        {
            return EvaluateReadState(selection, findAccount, capabilitiesOf);
        }

        var required = kind.RequiredCapability();
        foreach (var accountId in selection.Select(k => k.AccountId).Distinct())
        {
            if (findAccount(accountId) is not { } account)
            {
                return OperationAvailability.Denied(Strings.Reason_AccountMissing);
            }

            var name = DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100);
            if (!account.IsEnabled)
            {
                return OperationAvailability.Denied(UiCulture.Format(Strings.Reason_AccountDisabled, name));
            }

            if (account.AccessMode != AccessMode.Manage)
            {
                return OperationAvailability.Denied(UiCulture.Format(Strings.Reason_ReadOnly, name));
            }

            if ((capabilitiesOf(account) & required) != required)
            {
                return OperationAvailability.Denied(CapabilityReason(account.Protocol, kind, name));
            }
        }

        return OperationAvailability.Allowed;
    }

    /// <summary>
    /// True when Mark read/unread of the account's messages goes to the server: the account is enabled, in manage mode and
    /// its provider keeps a read state. Otherwise the read state is set in this application only.
    /// </summary>
    public static bool UsesServerReadState(AccountSettings account, ProviderCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.IsEnabled
            && account.AccessMode == AccessMode.Manage
            && (capabilities & ProviderCapabilities.MarkReadUnread) == ProviderCapabilities.MarkReadUnread;
    }

    /// <summary>
    /// Mark read/unread is available for every account: on the server where <see cref="UsesServerReadState"/> holds, else
    /// locally. The note explains the local-only case of the first such account. An enabled, managed account whose protocol
    /// keeps a server read state but whose provider reports no read support right now (provider unavailable) is refused,
    /// so an explicit mark is never silently downgraded to a local-only mark that the next sync would not correct.
    /// </summary>
    private static OperationAvailability EvaluateReadState(
        IReadOnlyCollection<MessageKey> selection,
        Func<AccountId, AccountSettings?> findAccount,
        Func<AccountSettings, ProviderCapabilities> capabilitiesOf)
    {
        string? note = null;
        foreach (var accountId in selection.Select(k => k.AccountId).Distinct())
        {
            if (findAccount(accountId) is not { } account)
            {
                return OperationAvailability.Denied(Strings.Reason_AccountMissing);
            }

            var capabilities = capabilitiesOf(account);
            if (account.IsEnabled
                && account.AccessMode == AccessMode.Manage
                && account.Protocol != MailProtocol.Pop3
                && (capabilities & ProviderCapabilities.MarkReadUnread) == 0)
            {
                var unavailable = DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100);
                return OperationAvailability.Denied(UiCulture.Format(Strings.Reason_ReadStateServerUnavailable, unavailable));
            }

            if (note is null && !UsesServerReadState(account, capabilities))
            {
                var name = DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100);
                note = account.Protocol == MailProtocol.Pop3
                    ? UiCulture.Format(Strings.Reason_Pop3NoReadState, name)
                    : UiCulture.Format(Strings.Note_ReadStateLocalOnly, name);
            }
        }

        return note is null ? OperationAvailability.Allowed : new OperationAvailability(true, null, note);
    }

    /// <summary>Why an account cannot run an operation, in protocol terms where the reason is a protocol limit.</summary>
    internal static string CapabilityReason(MailProtocol protocol, MessageOperationKind kind, string accountName) => (protocol, kind) switch
    {
        (MailProtocol.Pop3, MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread) => UiCulture.Format(Strings.Reason_Pop3NoReadState, accountName),
        (MailProtocol.Pop3, MessageOperationKind.Flag or MessageOperationKind.Unflag) => UiCulture.Format(Strings.Reason_Pop3NoFlags, accountName),
        (MailProtocol.Pop3, MessageOperationKind.MoveToTrash) => UiCulture.Format(Strings.Reason_Pop3NoTrash, accountName),
        (MailProtocol.Imap, MessageOperationKind.MoveToTrash) => UiCulture.Format(Strings.Reason_ImapNoMove, accountName),
        _ => UiCulture.Format(Strings.Reason_CapabilityMissing, accountName),
    };

    public static IReadOnlyList<MessageOperationRequest> BuildRequests(
        IEnumerable<MessageKey> selection,
        MessageOperationKind kind,
        Func<Guid> newOperationId)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(newOperationId);

        return
        [
            .. selection
                .Distinct()
                .GroupBy(k => k.AccountId)
                .Select(group => new MessageOperationRequest
                {
                    OperationId = newOperationId(),
                    AccountId = group.Key,
                    Kind = kind,
                    Messages = [.. group],
                }),
        ];
    }

    /// <summary>"Personal (2), Work (1)" for the delete confirmation.</summary>
    public static string DescribeAccounts(IEnumerable<MessageKey> selection, Func<AccountId, AccountSettings?> findAccount)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(findAccount);
        return string.Join(
            ", ",
            selection.Distinct().GroupBy(k => k.AccountId).Select(group =>
            {
                var name = findAccount(group.Key) is { } account
                    ? DisplayTextSanitizer.CleanSingleLine(account.DisplayName, 100)
                    : group.Key.ToString();
                return UiCulture.Format("{0} ({1})", name, group.Count());
            }));
    }
}
