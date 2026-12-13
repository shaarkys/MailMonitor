using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Desktop.Localization;
using MailMonitor.Desktop.Resources;
using MailMonitor.Security.Text;

namespace MailMonitor.Desktop.ViewModels;

/// <summary>Whether a message operation may run on the current selection, and why not.</summary>
internal sealed record OperationAvailability(bool IsAllowed, string? Reason)
{
    public static OperationAvailability Allowed { get; } = new(true, null);

    public static OperationAvailability Denied(string reason) => new(false, reason);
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
