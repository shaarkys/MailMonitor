using MailMonitor.Core.Accounts;
using MailMonitor.Core.Messages;

namespace MailMonitor.Core.Providers;

public enum MessageOperationKind
{
    MarkRead = 0,
    MarkUnread = 1,
    Flag = 2,
    Unflag = 3,
    MoveToTrash = 4,
    RestoreFromTrash = 5,
    Archive = 6,
    ReportSpam = 7,
    MoveToFolder = 8,
    DeletePermanently = 9,
}

public static class MessageOperationKindExtensions
{
    /// <summary>The capability a provider must declare to execute the operation.</summary>
    public static ProviderCapabilities RequiredCapability(this MessageOperationKind kind) => kind switch
    {
        MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread => ProviderCapabilities.MarkReadUnread,
        MessageOperationKind.Flag or MessageOperationKind.Unflag => ProviderCapabilities.FlagUnflag,
        MessageOperationKind.MoveToTrash => ProviderCapabilities.MoveToTrash,
        MessageOperationKind.RestoreFromTrash => ProviderCapabilities.RestoreFromTrash,
        MessageOperationKind.Archive => ProviderCapabilities.Archive,
        MessageOperationKind.ReportSpam => ProviderCapabilities.ReportSpam,
        MessageOperationKind.MoveToFolder => ProviderCapabilities.MoveToFolder,
        MessageOperationKind.DeletePermanently => ProviderCapabilities.PermanentDelete,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>True for operations that remove the message from its current location.</summary>
    public static bool IsDestructive(this MessageOperationKind kind) => kind is
        MessageOperationKind.MoveToTrash or MessageOperationKind.Archive or MessageOperationKind.ReportSpam
        or MessageOperationKind.MoveToFolder or MessageOperationKind.DeletePermanently;

    /// <summary>True when the result cannot be undone through the application.</summary>
    public static bool IsIrreversible(this MessageOperationKind kind) => kind == MessageOperationKind.DeletePermanently;
}

/// <summary>
/// A write operation on messages of exactly one account. Operations never cross account
/// boundaries; the application validates that every key belongs to <see cref="AccountId"/>.
/// </summary>
public sealed record MessageOperationRequest
{
    public required Guid OperationId { get; init; }

    public required AccountId AccountId { get; init; }

    public required MessageOperationKind Kind { get; init; }

    public required IReadOnlyList<MessageKey> Messages { get; init; }

    /// <summary>Target folder for <see cref="MessageOperationKind.MoveToFolder"/>.</summary>
    public string? TargetFolderId { get; init; }
}

/// <summary>State of a remote operation as known locally (spec section 8.3).</summary>
public enum OperationState
{
    Pending = 0,

    /// <summary>The server confirmed the change (for POP3: after a successful QUIT/UPDATE state).</summary>
    Confirmed = 1,

    /// <summary>The server rejected the change or it was never sent; server state is unchanged.</summary>
    Failed = 2,

    /// <summary>
    /// The outcome is unknown (e.g. connection lost after sending). Must not be blindly retried for
    /// destructive operations; resolved by the next synchronization.
    /// </summary>
    Ambiguous = 3,

    /// <summary>Rejected locally before contacting the server (read-only account, capability missing).</summary>
    Rejected = 4,
}

public sealed record MessageOperationOutcome(MessageKey Key, OperationState State, string? ErrorCode = null, string? Detail = null);

public sealed record MessageOperationResult(Guid OperationId, IReadOnlyList<MessageOperationOutcome> Outcomes)
{
    public bool AllConfirmed => Outcomes.Count > 0 && Outcomes.All(o => o.State == OperationState.Confirmed);
}
